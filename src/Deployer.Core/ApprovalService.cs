using System.Security.Cryptography;
using System.Text;
using Deployer.Core.Engine;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>Who is making a change, and whether they may start runs themselves.</summary>
/// <param name="MayRun">True when they hold the permission to run operations.</param>
public sealed record Editor(string Name, bool MayRun)
{
    /// <summary>The server itself (its command line, its tests): trusted like someone who may run.</summary>
    public static readonly Editor System = new("system", true);
}

/// <summary>
/// Everything that decides what the runs of a project's operations do: where its code comes from, its
/// environments and the hosting connections they go through, and every operation's name, steps and
/// schedule. Descriptions and notes are not part of it. Kept as JSON in a fixed order, so that two states
/// are the same exactly when their JSON is.
/// </summary>
public sealed class ProjectState
{
    public string SourceProviderKey { get; set; } = "";
    public SortedDictionary<string, string?> SourceConfig { get; set; } = [];
    public Guid? SourceCredentialId { get; set; }
    public List<EnvironmentState> Environments { get; set; } = [];
    public List<ConnectionState> Connections { get; set; } = [];
    public List<OperationState> Operations { get; set; } = [];

    public sealed class EnvironmentState
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Guid HostingConnectionId { get; set; }
        public string TargetTypeKey { get; set; } = "";
        public SortedDictionary<string, string?> Config { get; set; } = [];
    }

    public sealed class ConnectionState
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string ProviderKey { get; set; } = "";
        public SortedDictionary<string, string?> Config { get; set; } = [];
        public Guid? CredentialId { get; set; }
    }

    public sealed class OperationState
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public ScheduleDto? Schedule { get; set; }
        public List<StepState> Steps { get; set; } = [];
    }

    public sealed class StepState
    {
        public string Name { get; set; } = "";
        public string TypeKey { get; set; } = "";
        public SortedDictionary<string, string?> Config { get; set; } = [];
    }

    public static ProjectState Of(Project project, IEnumerable<HostingConnection> connections) => new()
    {
        SourceProviderKey = project.SourceProviderKey,
        SourceConfig = Present(CoreJson.ReadConfig(project.SourceConfigJson)),
        SourceCredentialId = project.SourceCredentialId,
        Environments = [.. project.Environments.OrderBy(e => e.Id).Select(e => new EnvironmentState
        {
            Id = e.Id, Name = e.Name, HostingConnectionId = e.HostingConnectionId, TargetTypeKey = e.TargetTypeKey,
            Config = Present(CoreJson.ReadConfig(e.ConfigJson)),
        })],
        Connections = [.. connections.OrderBy(c => c.Id).Select(c => new ConnectionState
        {
            Id = c.Id, Name = c.Name, ProviderKey = c.ProviderKey, Config = Present(CoreJson.ReadConfig(c.ConfigJson)), CredentialId = c.CredentialId,
        })],
        Operations = [.. project.Operations.OrderBy(o => o.Id).Select(o => new OperationState
        {
            Id = o.Id, Name = o.Name, Schedule = ScheduleOf(o),
            Steps = [.. CoreJson.Read<List<StepDto>>(o.StepsJson).Select(s => new StepState { Name = s.Name, TypeKey = s.TypeKey, Config = Present(s.Config) })],
        })],
    };

    private static ScheduleDto? ScheduleOf(Operation operation)
    {
        if (operation.ScheduleJson is null) return null;
        var schedule = CoreJson.Read<ScheduleDto>(operation.ScheduleJson);
        schedule.NextRunAt = null;
        return schedule;
    }

    /// <summary>Settings in a fixed order and without the empty ones, so that equal settings compare equal.</summary>
    private static SortedDictionary<string, string?> Present(IReadOnlyDictionary<string, string?> config) =>
        new(config.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal);

    public string ToJson() => CoreJson.Write(this);

    public static ProjectState? FromJson(string? json) => string.IsNullOrWhiteSpace(json) ? null : CoreJson.Read<ProjectState>(json);

    /// <summary>A short name for exactly this state. An approval names the state it was given for.</summary>
    public static string VersionOf(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];

    /// <summary>The part every operation of the project depends on, as JSON.</summary>
    public string SharedJson() => CoreJson.Write(new { SourceProviderKey, SourceConfig, SourceCredentialId, Environments, Connections });
}

/// <summary>
/// Editing a project decides what its next runs do, so it is a way of running. What someone who may run
/// operations saves is approved by that; what anyone else changes waits. While it waits, the operations it
/// touches cannot be started (by hand or by a schedule) and nothing more can be edited, until someone who
/// may run operations approves the changes or rejects them, which puts the approved state back.
/// </summary>
public sealed class ApprovalService(DeployerDbContext db, ProviderRegistry registry)
{
    public const string StartRefusal = "This operation waits for approval: it was changed by someone who may not run operations, or "
                                       + "nobody who may has approved it yet. Someone who may run operations has to approve the project's changes first.";

    private const string Locked = "has changes waiting for approval. They have to be approved or rejected before anything else is changed.";

    /// <summary>The project as it is now, including changes made in this unit of work that are not saved yet.</summary>
    public async Task<ProjectState> StateAsync(Project project, CancellationToken ct)
    {
        var ids = project.Environments.Select(e => e.HostingConnectionId).Distinct().ToList();
        // Tracked on purpose: a connection being changed in this unit of work is seen with its new values.
        var connections = await db.HostingConnections.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        return ProjectState.Of(project, connections);
    }

    /// <summary>True while the operation may not be started, by hand or by its schedule.</summary>
    public static bool Waits(Project project, Operation operation) => operation.SchedulePending || project.ApprovedJson is null;

    /// <summary>After something outside the project changed (a rejection elsewhere put a connection back): is it still as approved?</summary>
    public async Task RecheckAsync(Project project, CancellationToken ct)
    {
        var current = await StateAsync(project, ct);
        if (current.ToJson() == project.ApprovedJson)
        {
            Settle(project);
            return;
        }
        project.ApprovalPending = true;
        Hold(project, ProjectState.FromJson(project.ApprovedJson), current);
    }

    /// <summary>Refuses a change to a project whose earlier changes still wait. Call before changing it.</summary>
    public static void EnsureOpen(Project project)
    {
        if (project is { ApprovalPending: true, ApprovedJson: not null })
            throw new ValidationFailedException([$"'{project.Name}' {Locked}"]);
    }

    /// <summary>
    /// Refuses what a rejection could not undo: removing an operation or an environment deletes its
    /// history for good, so only someone who may run operations can remove one that was approved.
    /// </summary>
    public static void EnsureNothingApprovedIsRemoved(Project project, IEnumerable<Guid> keptEnvironments, IEnumerable<Guid> keptOperations, Editor editor)
    {
        if (editor.MayRun || ProjectState.FromJson(project.ApprovedJson) is not { } approved) return;
        var errors = new List<string>();
        errors.AddRange(approved.Environments.Where(e => !keptEnvironments.Contains(e.Id))
            .Select(e => $"Removing the environment '{e.Name}' deletes its deployment history for good, so it needs the permission to run operations."));
        errors.AddRange(approved.Operations.Where(o => !keptOperations.Contains(o.Id))
            .Select(o => $"Removing the operation '{o.Name}' deletes its run history for good, so it needs the permission to run operations."));
        if (errors.Count > 0) throw new ValidationFailedException(errors);
    }

    /// <summary>
    /// Decides, after a change and before it is saved, whether the project's operations may go on running.
    /// </summary>
    public async Task ReviewAsync(Project project, Editor editor, CancellationToken ct)
    {
        var current = await StateAsync(project, ct);
        var json = current.ToJson();
        if (project.ApprovedJson == json)
        {
            Settle(project); // unchanged, or changed back
        }
        else if (editor.MayRun && !project.ApprovalPending)
        {
            project.ApprovedJson = json;
            project.ApprovedBy = editor.Name;
            project.ApprovedAt = DateTime.UtcNow;
            Settle(project);
        }
        else
        {
            // Saving never approves what already waits: only the explicit approval does.
            project.ApprovalPending = true;
            project.ChangedBy = editor.Name;
            project.ChangedAt = DateTime.UtcNow;
            Hold(project, ProjectState.FromJson(project.ApprovedJson), current);
        }
    }

    /// <summary>Approves the waiting changes as described by <paramref name="version"/>; refused when they changed since.</summary>
    public async Task ApproveAsync(Project project, string version, string approver, CancellationToken ct)
    {
        if (!project.ApprovalPending) throw new ValidationFailedException(["This project has no changes waiting for approval."]);
        var json = (await StateAsync(project, ct)).ToJson();
        if (ProjectState.VersionOf(json) != version?.Trim())
            throw new ValidationFailedException(["The project changed again after this summary was made. Look at the changes again before approving."]);
        project.ApprovedJson = json;
        project.ApprovedBy = approver;
        project.ApprovedAt = DateTime.UtcNow;
        Settle(project);
    }

    /// <summary>
    /// Rejects the waiting changes: the project, and the hosting connections it uses, go back to what was
    /// last approved. Descriptions and notes stay as they are. Returns the other projects that use a
    /// connection this put back, for the caller to review.
    /// </summary>
    public async Task<List<Guid>> RejectAsync(Project project, CancellationToken ct)
    {
        if (!project.ApprovalPending) throw new ValidationFailedException(["This project has no changes waiting for approval."]);
        var approved = ProjectState.FromJson(project.ApprovedJson)
                       ?? throw new ValidationFailedException(["Nothing in this project was ever approved, so there is no state to go back to. Approve it, change it, or delete the project."]);

        var credentialIds = approved.Connections.Select(c => c.CredentialId).Append(approved.SourceCredentialId).OfType<Guid>().Distinct().ToList();
        if (await db.Credentials.CountAsync(c => credentialIds.Contains(c.Id), ct) != credentialIds.Count)
            throw new ValidationFailedException(["A credential the approved state used has been deleted since, so it cannot be put back as it was. Change the project by hand instead."]);

        project.SourceProviderKey = approved.SourceProviderKey;
        project.SourceConfigJson = CoreJson.Write(approved.SourceConfig);
        project.SourceCredentialId = approved.SourceCredentialId;
        project.UpdatedAt = DateTime.UtcNow;

        foreach (var added in project.Environments.Where(e => approved.Environments.All(a => a.Id != e.Id)).ToList())
        {
            project.Environments.Remove(added);
            db.Environments.Remove(added);
        }
        foreach (var was in approved.Environments)
        {
            if (project.Environments.FirstOrDefault(e => e.Id == was.Id) is not { } environment) continue;
            environment.Name = was.Name;
            environment.HostingConnectionId = was.HostingConnectionId;
            environment.TargetTypeKey = was.TargetTypeKey;
            environment.ConfigJson = CoreJson.Write(was.Config);
        }

        foreach (var added in project.Operations.Where(o => approved.Operations.All(a => a.Id != o.Id)).ToList())
        {
            project.Operations.Remove(added);
            db.Operations.Remove(added);
        }
        foreach (var was in approved.Operations)
        {
            if (project.Operations.FirstOrDefault(o => o.Id == was.Id) is not { } operation) continue;
            operation.Name = was.Name;
            operation.StepsJson = CoreJson.Write(was.Steps.Select(s => new StepDto { Name = s.Name, TypeKey = s.TypeKey, Config = s.Config.ToDictionary() }).ToList());
            operation.ScheduleJson = was.Schedule is null ? null : CoreJson.Write(was.Schedule);
            operation.NextRunAt = null;
        }

        var putBack = new List<Guid>();
        var ids = approved.Connections.Select(c => c.Id).ToList();
        foreach (var connection in await db.HostingConnections.Where(c => ids.Contains(c.Id)).ToListAsync(ct))
        {
            var was = approved.Connections.First(c => c.Id == connection.Id);
            var config = CoreJson.Write(was.Config);
            if (connection.Name == was.Name && connection.CredentialId == was.CredentialId
                && CoreJson.Write(new SortedDictionary<string, string?>(CoreJson.ReadConfig(connection.ConfigJson), StringComparer.Ordinal)) == config) continue;
            connection.Name = was.Name;
            connection.ConfigJson = config;
            connection.CredentialId = was.CredentialId;
            connection.UpdatedAt = DateTime.UtcNow;
            putBack.Add(connection.Id);
        }

        if ((await StateAsync(project, ct)).ToJson() == project.ApprovedJson) Settle(project);
        return putBack.Count == 0 ? [] : await db.Environments.Where(e => putBack.Contains(e.HostingConnectionId) && e.ProjectId != project.Id)
            .Select(e => e.ProjectId).Distinct().ToListAsync(ct);
    }

    /// <summary>Refuses a change to a hosting connection while a project that uses it has changes waiting.</summary>
    public async Task EnsureConnectionOpenAsync(Guid connectionId, CancellationToken ct)
    {
        var waiting = await db.Projects.AsNoTracking()
            .Where(p => p.ApprovalPending && p.ApprovedJson != null && p.Environments.Any(e => e.HostingConnectionId == connectionId))
            .Select(p => p.Name).ToListAsync(ct);
        if (waiting.Count > 0)
            throw new ValidationFailedException([$"This connection is used by '{waiting[0]}', which {Locked}"]);
    }

    /// <summary>Refuses deleting a connection that a rejection would have to put back.</summary>
    public async Task EnsureConnectionNotNeededAsync(Guid connectionId, CancellationToken ct)
    {
        var id = connectionId.ToString();
        var waiting = await db.Projects.AsNoTracking().Where(p => p.ApprovalPending && p.ApprovedJson != null && p.ApprovedJson.Contains(id))
            .Select(p => p.Name).ToListAsync(ct);
        if (waiting.Count > 0)
            throw new ValidationFailedException([$"'{waiting[0]}' used this connection when it was last approved and {Locked}"]);
    }

    /// <summary>After a hosting connection was changed (not saved yet): reviews every project that deploys through it.</summary>
    public async Task ReviewConnectionAsync(Guid connectionId, Editor editor, CancellationToken ct)
    {
        var projects = await db.Projects.AsSplitQuery().Include(p => p.Environments).Include(p => p.Operations)
            .Where(p => p.Environments.Any(e => e.HostingConnectionId == connectionId)).ToListAsync(ct);
        foreach (var project in projects) await ReviewAsync(project, editor, ct);
    }

    /// <summary>
    /// For databases from before whole projects were approved, once at start: a project whose operations
    /// were all approved under the earlier rules is approved as it stands; any other project that was
    /// never approved waits.
    /// </summary>
    public async Task AdoptAsync(CancellationToken ct)
    {
        var projects = await db.Projects.AsSplitQuery().Include(p => p.Environments).Include(p => p.Operations)
            .Where(p => p.ApprovedJson == null && !p.ApprovalPending).ToListAsync(ct);
        foreach (var project in projects)
        {
            var current = await StateAsync(project, ct);
            if (project.Operations.Count > 0 && project.Operations.All(o => o.ScheduleApprovedJson is not null && !o.SchedulePending))
            {
                project.ApprovedJson = current.ToJson();
                Settle(project);
            }
            else
            {
                project.ApprovalPending = true;
                Hold(project, null, current);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<ProjectApprovalDto> DescribeAsync(Project project, CancellationToken ct)
    {
        var approval = new ProjectApprovalDto
        {
            Pending = project.ApprovalPending,
            ApprovedBy = project.ApprovedBy,
            ApprovedAt = project.ApprovedAt,
            CanReject = project is { ApprovalPending: true, ApprovedJson: not null },
        };
        if (!project.ApprovalPending) return approval;
        var current = await StateAsync(project, ct);
        approval.Version = ProjectState.VersionOf(current.ToJson());
        approval.Changes = new StateChanges(registry).Describe(ProjectState.FromJson(project.ApprovedJson), current);
        approval.ChangedBy = project.ChangedBy;
        approval.ChangedAt = project.ChangedAt;
        return approval;
    }

    /// <summary>Nothing waits (any longer): every operation may run, and schedules that are on have a next start.</summary>
    private static void Settle(Project project)
    {
        project.ApprovalPending = false;
        project.ChangedBy = null;
        project.ChangedAt = null;
        foreach (var operation in project.Operations) Release(operation);
    }

    /// <summary>Holds the operations the waiting changes touch; the others go on running.</summary>
    private static void Hold(Project project, ProjectState? approved, ProjectState current)
    {
        var sharedChanged = approved is null || approved.SharedJson() != current.SharedJson();
        foreach (var operation in project.Operations)
        {
            var was = approved?.Operations.FirstOrDefault(o => o.Id == operation.Id);
            var now = current.Operations.First(o => o.Id == operation.Id);
            if (sharedChanged || was is null || CoreJson.Write(was) != CoreJson.Write(now))
            {
                operation.SchedulePending = true;
                operation.NextRunAt = null;
            }
            else Release(operation);
        }
    }

    private static void Release(Operation operation)
    {
        operation.SchedulePending = false;
        var schedule = operation.ScheduleJson is null ? null : CoreJson.Read<ScheduleDto>(operation.ScheduleJson);
        if (schedule is not { Enabled: true }) operation.NextRunAt = null;
        else operation.NextRunAt ??= ScheduleTimes.Next(schedule, DateTime.UtcNow, TimeZoneInfo.Local);
    }
}

/// <summary>
/// Says in plain sentences what differs between what was approved and what is there now. The approver
/// reads this, so it is made from the stored settings themselves, never from anything the editor wrote.
/// </summary>
public sealed class StateChanges(ProviderRegistry registry)
{
    private const int Longest = 120;

    public List<string> Describe(ProjectState? approved, ProjectState current)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var environment in (approved?.Environments ?? []).Concat(current.Environments))
            names[environment.Id.ToString()] = environment.Name;
        string Shown(string? value) => value is null ? "nothing"
            : names.TryGetValue(value, out var name) ? $"'{name}'"
            : $"'{(value.Length > Longest ? value[..Longest] + "…" : value)}'";
        string ConnectionName(Guid id) => current.Connections.FirstOrDefault(c => c.Id == id)?.Name
                                          ?? approved?.Connections.FirstOrDefault(c => c.Id == id)?.Name ?? "a connection that no longer exists";

        var lines = new List<string>();
        if (approved is null)
        {
            lines.Add("Nobody who may run operations has approved this project yet, so all of it is new.");
            lines.Add($"Source: {SourceName(current.SourceProviderKey)}{Settings(current.SourceConfig, registry.FindSource(current.SourceProviderKey)?.Descriptor.Fields, Shown)}"
                      + (current.SourceCredentialId is null ? ", without a credential." : ", with a credential."));
            foreach (var connection in current.Connections.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)) lines.Add($"{ConnectionLabel(connection)}{ConnectionSettings(connection, Shown)}.");
            foreach (var environment in current.Environments.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)) lines.Add(EnvironmentLine(environment, "", ConnectionName, Shown));
            foreach (var operation in current.Operations.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)) lines.AddRange(OperationLines(operation, "", Shown));
            return lines;
        }

        if (approved.SourceProviderKey != current.SourceProviderKey)
            lines.Add($"The source changed from {SourceName(approved.SourceProviderKey)} to {SourceName(current.SourceProviderKey)}.");
        lines.AddRange(Differences("Source", approved.SourceConfig, current.SourceConfig,
            registry.FindSource(current.SourceProviderKey)?.Descriptor.Fields, Shown));
        if (approved.SourceCredentialId != current.SourceCredentialId) lines.Add("Source: a different credential is used.");

        foreach (var connection in current.Connections.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (approved.Connections.FirstOrDefault(c => c.Id == connection.Id) is not { } was) continue; // new to the project: said with its environment
            var label = ConnectionLabel(connection);
            if (was.Name != connection.Name) lines.Add($"Hosting connection '{was.Name}' was renamed to '{connection.Name}'.");
            lines.AddRange(Differences(label, was.Config, connection.Config, registry.FindHosting(connection.ProviderKey)?.Descriptor.Fields, Shown));
            if (was.CredentialId != connection.CredentialId) lines.Add($"{label}: a different credential is used.");
        }

        foreach (var environment in approved.Environments.Where(e => current.Environments.All(c => c.Id != e.Id)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            lines.Add($"Environment '{environment.Name}' was removed.");
        foreach (var environment in current.Environments.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var target = registry.FindDeployment(environment.TargetTypeKey)?.Descriptor;
            if (approved.Environments.FirstOrDefault(e => e.Id == environment.Id) is not { } was)
            {
                lines.Add(EnvironmentLine(environment, " was added", ConnectionName, Shown));
                if (approved.Connections.All(c => c.Id != environment.HostingConnectionId)
                    && current.Connections.FirstOrDefault(c => c.Id == environment.HostingConnectionId) is { } fresh)
                    lines.Add($"{ConnectionLabel(fresh)}, which this project did not use before{ConnectionSettings(fresh, Shown)}.");
                continue;
            }
            var label = $"Environment '{environment.Name}'";
            if (was.Name != environment.Name) lines.Add($"Environment '{was.Name}' was renamed to '{environment.Name}'.");
            if (was.HostingConnectionId != environment.HostingConnectionId)
            {
                lines.Add($"{label} now goes through the hosting connection '{ConnectionName(environment.HostingConnectionId)}' instead of '{ConnectionName(was.HostingConnectionId)}'.");
                if (approved.Connections.All(c => c.Id != environment.HostingConnectionId)
                    && current.Connections.FirstOrDefault(c => c.Id == environment.HostingConnectionId) is { } fresh)
                    lines.Add($"{ConnectionLabel(fresh)}, which this project did not use before{ConnectionSettings(fresh, Shown)}.");
            }
            if (was.TargetTypeKey != environment.TargetTypeKey) lines.Add($"{label} is now a {target?.DisplayName ?? environment.TargetTypeKey}.");
            lines.AddRange(Differences(label, was.Config, environment.Config, target?.Fields, Shown));
        }

        foreach (var operation in approved.Operations.Where(o => current.Operations.All(c => c.Id != o.Id)).OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase))
            lines.Add($"Operation '{operation.Name}' was removed.");
        foreach (var operation in current.Operations.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (approved.Operations.FirstOrDefault(o => o.Id == operation.Id) is not { } was)
            {
                lines.AddRange(OperationLines(operation, " was added", Shown));
                continue;
            }
            var label = $"Operation '{operation.Name}'";
            if (was.Name != operation.Name) lines.Add($"Operation '{was.Name}' was renamed to '{operation.Name}'.");

            var before = ScheduleTimes.Describe(was.Schedule);
            var after = ScheduleTimes.Describe(operation.Schedule);
            var wasOn = was.Schedule is { Enabled: true };
            var isOn = operation.Schedule is { Enabled: true };
            if (!wasOn && isOn) lines.Add($"{label}: schedule turned on, {after}.");
            else if (wasOn && !isOn) lines.Add($"{label}: schedule turned off (it was {before}).");
            else if (isOn && before != after) lines.Add($"{label}: schedule changed from {before} to {after}.");
            else if (!isOn && CoreJson.Write(was.Schedule) != CoreJson.Write(operation.Schedule))
                lines.Add($"{label}: its schedule, which is turned off, was changed.");

            var old = was.Steps.ToDictionary(s => s.Name);
            var now = operation.Steps.ToDictionary(s => s.Name);
            foreach (var step in was.Steps.Where(s => !now.ContainsKey(s.Name)))
                lines.Add($"{label}: step '{step.Name}' ({StepType(step.TypeKey)}) was removed.");
            foreach (var step in operation.Steps)
            {
                var fields = registry.FindStep(step.TypeKey)?.Descriptor.Fields;
                if (!old.TryGetValue(step.Name, out var earlier))
                    lines.Add($"{label}: step '{step.Name}' was added, {StepType(step.TypeKey)}{Settings(step.Config, fields, Shown)}.");
                else if (earlier.TypeKey != step.TypeKey)
                    lines.Add($"{label}: step '{step.Name}' changed from {StepType(earlier.TypeKey)} to {StepType(step.TypeKey)}{Settings(step.Config, fields, Shown)}.");
                else
                    lines.AddRange(Differences($"{label}, step '{step.Name}'", earlier.Config, step.Config, fields, Shown));
            }
            var kept = operation.Steps.Select(s => s.Name).Where(old.ContainsKey).ToList();
            if (kept.Count > 1 && !was.Steps.Select(s => s.Name).Where(now.ContainsKey).SequenceEqual(kept))
                lines.Add($"{label}: the steps now run in this order: {string.Join(", ", operation.Steps.Select(s => s.Name))}.");
        }

        if (lines.Count == 0) lines.Add("Something changed that has no description; look the project over before approving.");
        return lines;
    }

    private IEnumerable<string> OperationLines(ProjectState.OperationState operation, string verb, Func<string?, string> shown)
    {
        yield return $"Operation '{operation.Name}'{verb}: "
                     + (operation.Schedule is { Enabled: true } ? $"scheduled {ScheduleTimes.Describe(operation.Schedule)}." : "no schedule, it runs only when someone starts it.");
        foreach (var (step, index) in operation.Steps.Select((s, i) => (s, i)))
            yield return $"Operation '{operation.Name}', step {index + 1} '{step.Name}': {StepType(step.TypeKey)}"
                         + $"{Settings(step.Config, registry.FindStep(step.TypeKey)?.Descriptor.Fields, shown)}.";
    }

    private string EnvironmentLine(ProjectState.EnvironmentState environment, string verb, Func<Guid, string> connectionName, Func<string?, string> shown)
    {
        var target = registry.FindDeployment(environment.TargetTypeKey)?.Descriptor;
        return $"Environment '{environment.Name}'{verb}: {target?.DisplayName ?? environment.TargetTypeKey} through the hosting connection "
               + $"'{connectionName(environment.HostingConnectionId)}'{Settings(environment.Config, target?.Fields, shown)}.";
    }

    private string ConnectionLabel(ProjectState.ConnectionState connection) =>
        $"Hosting connection '{connection.Name}' ({registry.FindHosting(connection.ProviderKey)?.Descriptor.DisplayName ?? connection.ProviderKey})";

    private string ConnectionSettings(ProjectState.ConnectionState connection, Func<string?, string> shown) =>
        Settings(connection.Config, registry.FindHosting(connection.ProviderKey)?.Descriptor.Fields, shown)
        + (connection.CredentialId is null ? ", without a credential" : ", with a credential");

    private static IEnumerable<string> Differences(
        string where, IReadOnlyDictionary<string, string?> was, IReadOnlyDictionary<string, string?> now,
        IReadOnlyList<FieldDescriptor>? fields, Func<string?, string> shown)
    {
        foreach (var key in was.Keys.Union(now.Keys).Order(StringComparer.Ordinal))
        {
            var before = was.GetValueOrDefault(key);
            var after = now.GetValueOrDefault(key);
            if (before == after) continue;
            var label = fields?.FirstOrDefault(f => f.Key == key)?.Label ?? key;
            yield return before is null ? $"{where}: '{label}' was set to {shown(after)}."
                : after is null ? $"{where}: '{label}' was cleared (it was {shown(before)})."
                : $"{where}: '{label}' changed from {shown(before)} to {shown(after)}.";
        }
    }

    private static string Settings(IReadOnlyDictionary<string, string?> config, IReadOnlyList<FieldDescriptor>? fields, Func<string?, string> shown)
    {
        var parts = config.Select(p => $"{fields?.FirstOrDefault(f => f.Key == p.Key)?.Label ?? p.Key} {shown(p.Value)}").ToList();
        return parts.Count == 0 ? "" : $" ({string.Join("; ", parts)})";
    }

    private string StepType(string key) => registry.FindStep(key)?.Descriptor.DisplayName ?? key;

    private string SourceName(string key) => registry.FindSource(key)?.Descriptor.DisplayName ?? key;
}
