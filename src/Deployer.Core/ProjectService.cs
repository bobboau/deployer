using System.Text.RegularExpressions;
using Deployer.Abstractions;
using Deployer.Core.Engine;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Reads and saves projects as whole aggregates (source, environments, operations). All validation is
/// driven by the descriptors in the registry; nothing here knows what any provider's settings mean.
/// </summary>
public sealed partial class ProjectService(DeployerDbContext db, ProviderRegistry registry, CredentialService credentials)
{
    private readonly ScheduleChanges _changes = new(registry);

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex StepName();

    public async Task<List<ProjectSummaryDto>> ListAsync(CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking().AsSplitQuery()
            .Include(p => p.Environments).Include(p => p.Operations)
            .OrderBy(p => p.Name).ToListAsync(ct);

        return [.. projects.Select(p =>
        {
            var source = registry.FindSource(p.SourceProviderKey);
            return new ProjectSummaryDto
            {
                Id = p.Id,
                Name = p.Name,
                Description = p.Description,
                SourceProviderName = source?.Descriptor.DisplayName ?? p.SourceProviderKey,
                SourceSummary = source?.Summarize(CoreJson.ReadConfig(p.SourceConfigJson)) ?? "",
                Environments = [.. p.Environments.OrderBy(e => e.SortOrder).Select(e => e.Name)],
                OperationCount = p.Operations.Count,
                UpdatedAt = p.UpdatedAt,
            };
        })];
    }

    public async Task<ProjectDto> GetAsync(Guid id, CancellationToken ct) => ToDto(await LoadAsync(id, tracking: false, ct));

    /// <param name="editor">Who is saving; schedules they may not start themselves wait for approval. Null: the server itself.</param>
    public async Task<ProjectDto> CreateAsync(ProjectDto dto, CancellationToken ct, Editor? editor = null)
    {
        await ValidateAsync(dto, ct);
        var project = new Project { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
        db.Projects.Add(project);
        Apply(project, dto);
        ReviewSchedules(project, editor ?? Editor.System);
        await db.SaveChangesAsync(ct);
        return ToDto(project);
    }

    /// <param name="editor">Who is saving; schedules they may not start themselves wait for approval. Null: the server itself.</param>
    public async Task<ProjectDto> UpdateAsync(Guid id, ProjectDto dto, CancellationToken ct, Editor? editor = null)
    {
        await ValidateAsync(dto, ct);
        var project = await LoadAsync(id, tracking: true, ct);
        Apply(project, dto);
        ReviewSchedules(project, editor ?? Editor.System);
        await db.SaveChangesAsync(ct);
        return ToDto(project);
    }

    /// <summary>
    /// After a save: decides for every operation whether its schedule may go on running. What someone who
    /// may run operations saves is approved by that. Anyone else leaves the schedule running only if nothing
    /// a scheduled start depends on differs from what was approved; otherwise it waits.
    /// </summary>
    private static void ReviewSchedules(Project project, Editor editor)
    {
        var now = DateTime.UtcNow;
        foreach (var operation in project.Operations)
        {
            var snapshot = ScheduleSnapshot.Of(project, operation);
            var json = snapshot.ToJson();
            if (editor.MayRun)
            {
                if (operation.ScheduleApprovedJson != json || operation.SchedulePending)
                {
                    operation.ScheduleApprovedJson = json;
                    operation.ScheduleApprovedBy = editor.Name;
                    operation.ScheduleApprovedAt = now;
                }
                Settle(operation, snapshot.Schedule, now);
            }
            else if (snapshot.Schedule is not { Enabled: true })
            {
                // Nothing starts by itself, so nothing waits. Turning it on again later is a change to approve.
                if (ScheduleSnapshot.FromJson(operation.ScheduleApprovedJson) is { Schedule: { Enabled: true } } approved)
                {
                    approved.Schedule.Enabled = false;
                    operation.ScheduleApprovedJson = approved.ToJson();
                }
                Settle(operation, snapshot.Schedule, now);
            }
            else if (operation.ScheduleApprovedJson == json)
            {
                Settle(operation, snapshot.Schedule, now);
            }
            else
            {
                operation.SchedulePending = true;
                operation.ScheduleRequestedBy = editor.Name;
                operation.ScheduleRequestedAt = now;
                operation.NextRunAt = null;
            }
        }
    }

    /// <summary>Nothing waits (any longer): the schedule, if it is on, has a next start.</summary>
    private static void Settle(Operation operation, ScheduleDto? schedule, DateTime now)
    {
        operation.SchedulePending = false;
        operation.ScheduleRequestedBy = null;
        operation.ScheduleRequestedAt = null;
        if (schedule is not { Enabled: true }) operation.NextRunAt = null;
        else operation.NextRunAt ??= ScheduleTimes.Next(schedule, now, TimeZoneInfo.Local);
    }

    /// <summary>
    /// Approves the waiting schedule of an operation, as it is described by <paramref name="version"/>.
    /// Refused when it changed since the approver looked, so that nothing unseen is approved.
    /// </summary>
    public async Task<ProjectDto> ApproveScheduleAsync(Guid operationId, string version, string approver, CancellationToken ct)
    {
        var (project, operation) = await LoadOperationAsync(operationId, ct);
        if (!operation.SchedulePending) throw new ValidationFailedException(["This schedule is not waiting for approval."]);
        var snapshot = ScheduleSnapshot.Of(project, operation);
        var json = snapshot.ToJson();
        if (ScheduleSnapshot.VersionOf(json) != version?.Trim())
            throw new ValidationFailedException(["The operation changed again after this summary was made. Look at the changes again before approving."]);

        operation.ScheduleApprovedJson = json;
        operation.ScheduleApprovedBy = approver;
        operation.ScheduleApprovedAt = DateTime.UtcNow;
        Settle(operation, snapshot.Schedule, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        return ToDto(project);
    }

    /// <summary>Rejects the waiting schedule: it is turned off. The operation itself stays as it was edited.</summary>
    public async Task<ProjectDto> RejectScheduleAsync(Guid operationId, CancellationToken ct)
    {
        var (project, operation) = await LoadOperationAsync(operationId, ct);
        if (!operation.SchedulePending) throw new ValidationFailedException(["This schedule is not waiting for approval."]);
        var schedule = CoreJson.Read<ScheduleDto>(operation.ScheduleJson);
        schedule.Enabled = false;
        schedule.NextRunAt = null;
        operation.ScheduleJson = CoreJson.Write(schedule);
        Settle(operation, schedule, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        return ToDto(project);
    }

    /// <summary>
    /// Schedules that were running before approvals existed keep running: what they do now is recorded as
    /// approved, so that later changes have something to be compared with. Run once when the server starts.
    /// </summary>
    public async Task AdoptExistingSchedulesAsync(CancellationToken ct)
    {
        var unrecorded = await db.Operations.AsNoTracking()
            .Where(o => o.ScheduleApprovedJson == null && !o.SchedulePending).Select(o => o.ProjectId).Distinct().ToListAsync(ct);
        foreach (var projectId in unrecorded)
        {
            var project = await LoadAsync(projectId, tracking: true, ct);
            foreach (var operation in project.Operations.Where(o => o.ScheduleApprovedJson is null && !o.SchedulePending))
            {
                operation.ScheduleApprovedJson = ScheduleSnapshot.Of(project, operation).ToJson();
                // No name and no time: nobody approved it, it was simply there.
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<(Project Project, Operation Operation)> LoadOperationAsync(Guid operationId, CancellationToken ct)
    {
        var projectId = await db.Operations.AsNoTracking().Where(o => o.Id == operationId).Select(o => (Guid?)o.ProjectId).FirstOrDefaultAsync(ct)
                        ?? throw new NotFoundException("Operation");
        var project = await LoadAsync(projectId, tracking: true, ct);
        return (project, project.Operations.First(o => o.Id == operationId));
    }

    private ScheduleApprovalDto? ApprovalOf(Project project, Operation operation)
    {
        if (operation.ScheduleJson is null || !operation.SchedulePending && CoreJson.Read<ScheduleDto>(operation.ScheduleJson) is { Enabled: false })
            return null;
        var approval = new ScheduleApprovalDto
        {
            Pending = operation.SchedulePending,
            ApprovedBy = operation.ScheduleApprovedBy,
            ApprovedAt = operation.ScheduleApprovedAt,
        };
        if (!operation.SchedulePending) return approval;
        var snapshot = ScheduleSnapshot.Of(project, operation);
        approval.Version = ScheduleSnapshot.VersionOf(snapshot.ToJson());
        approval.Changes = _changes.Describe(ScheduleSnapshot.FromJson(operation.ScheduleApprovedJson), snapshot);
        approval.RequestedBy = operation.ScheduleRequestedBy;
        approval.RequestedAt = operation.ScheduleRequestedAt;
        return approval;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        db.Projects.Remove(await LoadAsync(id, tracking: true, ct));
        await db.SaveChangesAsync(ct);
    }

    public async Task<TestResultDto> TestSourceAsync(TestSourceRequest request, CancellationToken ct)
    {
        var provider = registry.FindSource(request.ProviderKey);
        if (provider is null) return new TestResultDto(false, "Unknown source provider.");
        return await TestAsync(context => provider.TestAsync(context, ct), request, ct);
    }

    /// <summary>Checks an environment's target through its hosting connection, before or after saving.</summary>
    public async Task<TestResultDto> TestEnvironmentAsync(TestEnvironmentRequest request, CancellationToken ct)
    {
        var target = registry.FindDeployment(request.TargetTypeKey);
        if (target is null) return new TestResultDto(false, "Choose what kind of target this is.");
        var connection = await db.HostingConnections.AsNoTracking().FirstOrDefaultAsync(h => h.Id == request.HostingConnectionId, ct);
        if (connection is null) return new TestResultDto(false, "Choose a hosting connection.");
        if (connection.ProviderKey != target.Descriptor.HostingProviderKey)
            return new TestResultDto(false, "That kind of target does not belong to the chosen hosting connection.");
        try
        {
            var result = await target.TestAsync(new DeploymentContext(
                new ProviderContext(CoreJson.ReadConfig(connection.ConfigJson), await credentials.ResolveAsync(connection.CredentialId, ct)),
                request.Config), ct);
            return new TestResultDto(result.Ok, result.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TestResultDto(false, ex.Message);
        }
    }

    private async Task<TestResultDto> TestAsync(Func<ProviderContext, Task<ProviderTestResult>> test, TestSourceRequest request, CancellationToken ct)
    {
        try
        {
            var result = await test(new ProviderContext(request.Config, await credentials.ResolveAsync(request.CredentialId, ct)));
            return new TestResultDto(result.Ok, result.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TestResultDto(false, ex.Message);
        }
    }

    public async Task<List<EnvironmentStatusDto>> EnvironmentStatusAsync(Guid projectId, CancellationToken ct)
    {
        var project = await LoadAsync(projectId, tracking: false, ct);
        var result = new List<EnvironmentStatusDto>();
        foreach (var environment in project.Environments.OrderBy(e => e.SortOrder))
        {
            var history = db.Deployments.AsNoTracking().Where(d => d.EnvironmentId == environment.Id);
            var current = await history.Where(d => d.Status == DeploymentStatus.Succeeded)
                .OrderByDescending(d => d.FinishedAt).FirstOrDefaultAsync(ct);
            var last = await history.OrderByDescending(d => d.StartedAt).FirstOrDefaultAsync(ct);
            var provider = registry.FindDeployment(environment.TargetTypeKey);
            result.Add(new EnvironmentStatusDto
            {
                EnvironmentId = environment.Id,
                Name = environment.Name,
                HostingConnectionName = environment.HostingConnection?.Name ?? "",
                TargetTypeName = provider?.Descriptor.DisplayName ?? environment.TargetTypeKey,
                Target = provider?.Summarize(CoreJson.ReadConfig(environment.ConfigJson)) ?? "",
                CurrentLabel = current?.ItemLabel,
                DeployedAt = current?.FinishedAt,
                LastAttemptStatus = last?.Status.ToString(),
            });
        }
        return result;
    }

    public async Task<List<DeploymentDto>> DeploymentsAsync(Guid projectId, int limit, CancellationToken ct)
    {
        var project = await LoadAsync(projectId, tracking: false, ct);
        var names = project.Environments.ToDictionary(e => e.Id, e => e.Name);
        var records = await db.Deployments.AsNoTracking().Where(d => d.ProjectId == projectId)
            .OrderByDescending(d => d.StartedAt).Take(Math.Clamp(limit, 1, 200)).ToListAsync(ct);
        return [.. records.Select(d => new DeploymentDto
        {
            Id = d.Id, EnvironmentId = d.EnvironmentId, EnvironmentName = names.GetValueOrDefault(d.EnvironmentId, ""),
            RunId = d.RunId, ItemKind = d.ItemKind, ItemId = d.ItemId, ItemLabel = d.ItemLabel, ArtifactName = d.ArtifactName,
            Status = d.Status.ToString(), Message = d.Message, StartedAt = d.StartedAt, FinishedAt = d.FinishedAt,
        })];
    }

    private async Task<Project> LoadAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = db.Projects.AsSplitQuery()
            .Include(p => p.Environments).ThenInclude(e => e.HostingConnection)
            .Include(p => p.Operations);
        return await (tracking ? query : query.AsNoTracking()).FirstOrDefaultAsync(p => p.Id == id, ct)
               ?? throw new NotFoundException("Project");
    }

    private void Apply(Project project, ProjectDto dto)
    {
        project.Name = dto.Name.Trim();
        project.Description = Blank(dto.Description);
        project.Notes = Blank(dto.Notes);
        project.SourceProviderKey = dto.SourceProviderKey;
        project.SourceConfigJson = CoreJson.Write(Clean(dto.SourceConfig, registry.RequireSource(dto.SourceProviderKey).Descriptor.Fields));
        project.SourceCredentialId = dto.SourceCredentialId;
        project.UpdatedAt = DateTime.UtcNow;

        foreach (var removed in project.Environments.Where(e => dto.Environments.All(d => d.Id != e.Id)).ToList())
        {
            project.Environments.Remove(removed);
            db.Environments.Remove(removed);
        }
        foreach (var (item, order) in dto.Environments.Select((e, i) => (e, i)))
        {
            var entity = project.Environments.FirstOrDefault(e => e.Id == item.Id);
            if (entity is null)
            {
                // Ids come from the client, so EF must be told explicitly that this row is new.
                entity = new DeploymentEnvironment { Id = item.Id, ProjectId = project.Id };
                project.Environments.Add(entity);
                db.Environments.Add(entity);
            }
            entity.Name = item.Name.Trim();
            entity.HostingConnectionId = item.HostingConnectionId!.Value;
            entity.TargetTypeKey = item.TargetTypeKey;
            entity.ConfigJson = CoreJson.Write(Clean(item.Config, registry.RequireDeployment(item.TargetTypeKey).Descriptor.Fields));
            entity.SortOrder = order;
        }

        foreach (var removed in project.Operations.Where(o => dto.Operations.All(d => d.Id != o.Id)).ToList())
        {
            project.Operations.Remove(removed);
            db.Operations.Remove(removed);
        }
        foreach (var (item, order) in dto.Operations.Select((o, i) => (o, i)))
        {
            var entity = project.Operations.FirstOrDefault(o => o.Id == item.Id);
            if (entity is null)
            {
                entity = new Operation { Id = item.Id, ProjectId = project.Id };
                project.Operations.Add(entity);
                db.Operations.Add(entity);
            }
            entity.Name = item.Name.Trim();
            entity.Description = Blank(item.Description);
            entity.Notes = Blank(item.Notes);
            entity.SortOrder = order;
            SetSchedule(entity, item.Schedule);
            entity.StepsJson = CoreJson.Write(item.Steps.Select(s => new StepDto
            {
                Name = s.Name.Trim(),
                TypeKey = s.TypeKey,
                Config = Clean(s.Config, registry.FindStep(s.TypeKey)!.Descriptor.Fields),
            }).ToList());
        }
    }

    /// <summary>Stores the schedule; the next start is worked out again only when the schedule changed.</summary>
    private static void SetSchedule(Operation entity, ScheduleDto? schedule)
    {
        if (schedule is not null) schedule.NextRunAt = null;
        var json = schedule is null ? null : CoreJson.Write(schedule);
        if (json == entity.ScheduleJson && (entity.NextRunAt is not null || schedule is not { Enabled: true })) return;
        entity.ScheduleJson = json;
        entity.NextRunAt = schedule is { Enabled: true } ? ScheduleTimes.Next(schedule, DateTime.UtcNow, TimeZoneInfo.Local) : null;
    }

    private static ScheduleDto? ReadSchedule(Operation operation)
    {
        if (operation.ScheduleJson is null) return null;
        var schedule = CoreJson.Read<ScheduleDto>(operation.ScheduleJson);
        schedule.NextRunAt = operation.NextRunAt;
        return schedule;
    }

    private ProjectDto ToDto(Project project) => new()
    {
        Id = project.Id,
        Name = project.Name,
        Description = project.Description,
        Notes = project.Notes,
        SourceProviderKey = project.SourceProviderKey,
        SourceConfig = CoreJson.ReadConfig(project.SourceConfigJson),
        SourceCredentialId = project.SourceCredentialId,
        Environments = [.. project.Environments.OrderBy(e => e.SortOrder).Select(e => new EnvironmentDto
        {
            Id = e.Id, Name = e.Name, HostingConnectionId = e.HostingConnectionId, TargetTypeKey = e.TargetTypeKey,
            Config = CoreJson.ReadConfig(e.ConfigJson),
        })],
        Operations = [.. project.Operations.OrderBy(o => o.SortOrder).Select(o => new OperationDto
        {
            Id = o.Id, Name = o.Name, Description = o.Description, Notes = o.Notes, Steps = CoreJson.Read<List<StepDto>>(o.StepsJson),
            Schedule = ReadSchedule(o),
            ScheduleApproval = ApprovalOf(project, o),
        })],
    };

    private async Task ValidateAsync(ProjectDto dto, CancellationToken ct)
    {
        var errors = new List<string>();
        var credentialTypes = await db.Credentials.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.TypeKey, ct);
        var hostingProviders = await db.HostingConnections.AsNoTracking().ToDictionaryAsync(h => h.Id, h => h.ProviderKey, ct);

        if (string.IsNullOrWhiteSpace(dto.Name)) errors.Add("Project name is required.");

        if (registry.FindSource(dto.SourceProviderKey)?.Descriptor is { } source)
            CheckProvider("Source", source, dto.SourceConfig, dto.SourceCredentialId);
        else
            errors.Add("Choose a source provider.");

        foreach (var environment in dto.Environments)
        {
            if (environment.Id == Guid.Empty) environment.Id = Guid.NewGuid();
            var where = string.IsNullOrWhiteSpace(environment.Name) ? "Environment" : $"Environment '{environment.Name}'";
            if (string.IsNullOrWhiteSpace(environment.Name)) errors.Add("Every environment needs a name.");
            if (environment.HostingConnectionId is not { } connectionId || !hostingProviders.TryGetValue(connectionId, out var hostingKey))
            {
                errors.Add($"{where}: choose a hosting connection.");
            }
            else if (registry.FindDeployment(environment.TargetTypeKey)?.Descriptor is not { } target)
            {
                errors.Add($"{where}: choose what kind of target it is.");
            }
            else if (target.HostingProviderKey != hostingKey)
            {
                errors.Add($"{where}: {target.DisplayName} is not something its hosting connection can deploy to.");
            }
            else
            {
                foreach (var field in target.Fields.Where(f => f.Required && string.IsNullOrWhiteSpace(environment.Config.GetValueOrDefault(f.Key))))
                    errors.Add($"{where}: {field.Label} is required.");
            }
        }
        foreach (var duplicate in Duplicates(dto.Environments.Select(e => e.Name)))
            errors.Add($"Two environments are named '{duplicate}'.");

        var environmentIds = dto.Environments.Select(e => e.Id).ToHashSet();
        foreach (var operation in dto.Operations)
        {
            if (operation.Id == Guid.Empty) operation.Id = Guid.NewGuid();
            var where = string.IsNullOrWhiteSpace(operation.Name) ? "Operation" : $"Operation '{operation.Name}'";
            if (string.IsNullOrWhiteSpace(operation.Name)) errors.Add("Every operation needs a name.");
            if (operation.Steps.Count == 0) errors.Add($"{where} has no steps.");
            if (operation.Schedule is { } schedule) errors.AddRange(ScheduleTimes.Problems(schedule).Select(p => $"{where}: {p}"));

            var earlier = new HashSet<string>();
            foreach (var (step, index) in operation.Steps.Select((s, i) => (s, i)))
            {
                var at = $"{where}, step {index + 1}";
                var type = registry.FindStep(step.TypeKey)?.Descriptor;
                if (type is null)
                {
                    errors.Add($"{at}: choose a step type.");
                    continue;
                }
                if (!StepName().IsMatch(step.Name.Trim()))
                    errors.Add($"{at}: the name must start with a letter and contain only letters, digits and underscores.");
                else if (earlier.Contains(step.Name.Trim()))
                    errors.Add($"{at}: the name '{step.Name}' is already used by an earlier step.");

                foreach (var field in type.Fields)
                {
                    var value = step.Config.GetValueOrDefault(field.Key);
                    if (field.Required && string.IsNullOrWhiteSpace(value))
                        errors.Add($"{at} ({type.DisplayName}): {field.Label} is required.");
                    if (field.Kind == FieldKind.Environment && !string.IsNullOrWhiteSpace(value) &&
                        !(Guid.TryParse(value, out var environmentId) && environmentIds.Contains(environmentId)))
                        errors.Add($"{at} ({type.DisplayName}): {field.Label} refers to an environment that is not in this project.");
                    foreach (var reference in Expressions(value).Where(r => !earlier.Contains(r)))
                        errors.Add($"{at} ({type.DisplayName}): {field.Label} refers to '${{{reference}}}', but no earlier step is named '{reference}'.");
                }
                earlier.Add(step.Name.Trim());
            }
        }

        if (errors.Count > 0) throw new ValidationFailedException(errors);

        void CheckProvider(string where, ProviderDescriptor provider, Dictionary<string, string?> config, Guid? credentialId)
        {
            foreach (var field in provider.Fields.Where(f => f.Required && string.IsNullOrWhiteSpace(config.GetValueOrDefault(f.Key))))
                errors.Add($"{where}: {field.Label} is required.");

            if (credentialId is null)
            {
                if (!provider.AllowsAnonymous) errors.Add($"{where}: {provider.DisplayName} needs a credential.");
            }
            else if (!credentialTypes.TryGetValue(credentialId.Value, out var typeKey))
            {
                errors.Add($"{where}: the selected credential no longer exists.");
            }
            else if (!provider.CredentialTypeKeys.Contains(typeKey))
            {
                errors.Add($"{where}: the selected credential is not of a type {provider.DisplayName} can use.");
            }
        }
    }

    private static IEnumerable<string> Expressions(string? value) => Engine.Expressions.ReferencedSteps(value).Distinct();

    private static IEnumerable<string> Duplicates(IEnumerable<string> names) =>
        names.Select(n => n.Trim()).Where(n => n.Length > 0)
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key);

    /// <summary>Keeps only the values the descriptor declares, so stale or unexpected keys are never stored.</summary>
    private static Dictionary<string, string?> Clean(Dictionary<string, string?> values, IReadOnlyList<FieldDescriptor> fields) =>
        fields.Where(f => !string.IsNullOrWhiteSpace(values.GetValueOrDefault(f.Key)))
            .ToDictionary(f => f.Key, f => values[f.Key]?.Trim());

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
