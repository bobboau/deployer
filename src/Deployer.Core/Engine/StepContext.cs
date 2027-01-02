using Deployer.Abstractions;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core.Engine;

internal sealed class StepContext : IStepContext
{
    public required Guid RunId { get; init; }
    public required IStepConfig Config { get; init; }
    public required string? Input { get; init; }
    public required Action<string> Logger { get; init; }
    public required ISourceAccess Source { get; init; }
    public required IDeploymentAccess Deployments { get; init; }
    public required IFileAccess Files { get; init; }
    public required ISecretAccess Secrets { get; init; }

    public void Log(string message) => Logger(message);
}

internal sealed class SecretAccess(Guid runId, RunSecrets secrets) : ISecretAccess
{
    private const string Marker = "secret";

    public System.Text.Json.Nodes.JsonNode Keep(string value) =>
        new System.Text.Json.Nodes.JsonObject { [Marker] = secrets.Keep(runId, value) };

    public string Reveal(System.Text.Json.Nodes.JsonNode? reference)
    {
        if (reference is not System.Text.Json.Nodes.JsonObject item || item[Marker] is not System.Text.Json.Nodes.JsonValue id)
            throw new StepFailedException("This needs a secret typed during the run: refer to the step that asks for it.");
        return secrets.Find(runId, id.ToString())
               ?? throw new StepFailedException("The secret typed for this run is gone: secrets are kept in memory only, and the server restarted since. Start the operation again.");
    }
}

/// <summary>Binds the project's configured source to whichever provider implements it.</summary>
internal sealed class SourceAccess(
    string providerKey, IReadOnlyDictionary<string, string?> config, Guid? credentialId,
    ProviderRegistry registry, CredentialService credentials) : ISourceAccess
{
    public SourceAccess(Project project, ProviderRegistry registry, CredentialService credentials)
        : this(project.SourceProviderKey, CoreJson.ReadConfig(project.SourceConfigJson), project.SourceCredentialId, registry, credentials)
    {
    }

    public ISourceProvider Provider { get; } = registry.RequireSource(providerKey);

    public async Task<ProviderContext> ContextAsync(CancellationToken ct) =>
        new(config, await credentials.ResolveAsync(credentialId, ct));

    public async Task<IReadOnlyList<FieldOption>> ListBranchesAsync(CancellationToken ct) =>
        await Provider.ListBranchesAsync(await ContextAsync(ct), ct);

    public async Task<IReadOnlyList<SourceItem>> ListReleasesAsync(SourceQuery query, CancellationToken ct) =>
        await Provider.ListReleasesAsync(await ContextAsync(ct), query, ct);

    public async Task<IReadOnlyList<SourceItem>> ListBuildsAsync(SourceQuery query, CancellationToken ct) =>
        await Provider.ListBuildsAsync(await ContextAsync(ct), query, ct);

    public async Task<IReadOnlyList<SourceItem>> ListTagsAsync(SourceQuery query, CancellationToken ct) =>
        await Provider.ListTagsAsync(await ContextAsync(ct), query, ct);

    public async Task<IReadOnlyList<SourceItem>> ListMergesAsync(SourceQuery query, CancellationToken ct) =>
        await Provider.ListMergesAsync(await ContextAsync(ct), query, ct);

    public async Task<Stream> OpenArtifactAsync(SourceArtifact artifact, CancellationToken ct) =>
        await Provider.OpenArtifactAsync(await ContextAsync(ct), artifact, ct);
}

/// <summary>
/// Moves an artifact from the project's source to one of its environments and records the attempt.
/// Source and deployment providers never meet: the artifact passes between them as a local file.
/// </summary>
internal sealed class DeploymentAccess(
    Guid runId,
    Project project,
    SourceAccess source,
    ProviderRegistry registry,
    CredentialService credentials,
    EnvironmentLocks locks,
    DeployerDbContext db,
    Action<string> log) : IDeploymentAccess
{
    public string EnvironmentName(Guid environmentId) => Environment(environmentId).Name;

    private DeploymentEnvironment Environment(Guid id) =>
        project.Environments.FirstOrDefault(e => e.Id == id)
        ?? throw new StepFailedException("The step refers to an environment that no longer exists in this project.");

    public async Task DeployAsync(DeployRequest request, CancellationToken ct)
    {
        var environment = Environment(request.EnvironmentId);
        var provider = registry.RequireDeployment(environment.TargetTypeKey);
        var connection = environment.HostingConnection
                         ?? throw new StepFailedException($"Environment '{environment.Name}' has no hosting connection.");
        var item = request.Item;
        var artifact = ArtifactTools.Select(item, request.ArtifactPattern);

        var record = new DeploymentRecord
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            EnvironmentId = environment.Id,
            RunId = runId,
            ItemKind = item.Kind,
            ItemId = item.Id,
            ItemLabel = item.Label,
            ItemJson = CoreJson.Write(item),
            ArtifactName = artifact.Name,
            Status = DeploymentStatus.InProgress,
            StartedAt = DateTime.UtcNow,
            // Recorded, so that "what is deployed where" tells the truth while it is there, and marked, so
            // that the item never counts as having been deployed.
            StandIn = request.StandIn,
        };
        db.Deployments.Add(record);
        await db.SaveChangesAsync(ct);

        DeploymentOutcome outcome;
        var directory = Path.Combine(Path.GetTempPath(), "deployer", record.Id.ToString("N"));
        var gate = locks.For(environment.Id);
        var held = false;
        try
        {
            if (!gate.Wait(0, ct))
            {
                log($"Waiting for another deployment to '{environment.Name}' to finish.");
                await gate.WaitAsync(ct);
            }
            held = true;

            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "artifact");
            log($"Downloading artifact '{artifact.Name}' of '{item.Label}'.");
            await using (var download = await source.Provider.OpenArtifactAsync(await source.ContextAsync(ct), artifact, ct))
            await using (var file = File.Create(path))
            {
                await download.CopyToAsync(file, ct);
            }
            log($"Downloaded {new FileInfo(path).Length / 1024.0 / 1024.0:0.0} MB.");

            if (request.UnwrapInnerArchive) path = ArtifactTools.UnwrapInnerArchive(path, log);

            var context = new DeploymentContext(
                new ProviderContext(CoreJson.ReadConfig(connection.ConfigJson), await credentials.ResolveAsync(connection.CredentialId, ct)),
                CoreJson.ReadConfig(environment.ConfigJson));
            log($"Deploying to '{environment.Name}' through '{connection.Name}'.");
            outcome = await provider.DeployAsync(context, new DeploymentPackage(item, artifact, path), log, ct);
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(record, false, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            outcome = new DeploymentOutcome(false, ex.Message);
        }
        finally
        {
            if (held) gate.Release();
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }

        await FinishAsync(record, outcome.Succeeded, outcome.Message);
        if (!outcome.Succeeded)
            throw new StepFailedException($"Deployment to '{environment.Name}' failed: {outcome.Message ?? "no reason given."}");
        if (!string.IsNullOrWhiteSpace(outcome.Message)) log(outcome.Message);
    }

    private async Task FinishAsync(DeploymentRecord record, bool succeeded, string? message)
    {
        record.Status = succeeded ? DeploymentStatus.Succeeded : DeploymentStatus.Failed;
        record.Message = message;
        record.FinishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private IExportProvider Exporter(DeploymentEnvironment environment) =>
        registry.FindExport(environment.TargetTypeKey)
        ?? throw new StepFailedException($"'{environment.Name}' is not something that can be exported to a file.");

    public string ExportExtension(Guid environmentId) => Exporter(Environment(environmentId)).FileExtension;

    private readonly Dictionary<Guid, DeploymentContext> _contexts = [];
    private readonly SemaphoreSlim _contextGate = new(1, 1);

    /// <summary>
    /// The environment's settings and sign-in, read once per step: a step may ask for many files at the
    /// same time, and the database connection behind the credentials serves one caller at a time.
    /// </summary>
    private async Task<DeploymentContext> ContextAsync(DeploymentEnvironment environment, CancellationToken ct)
    {
        await _contextGate.WaitAsync(ct);
        try
        {
            if (_contexts.TryGetValue(environment.Id, out var known)) return known;
            var connection = environment.HostingConnection
                             ?? throw new StepFailedException($"Environment '{environment.Name}' has no hosting connection.");
            return _contexts[environment.Id] = new DeploymentContext(
                new ProviderContext(CoreJson.ReadConfig(connection.ConfigJson), await credentials.ResolveAsync(connection.CredentialId, ct)),
                CoreJson.ReadConfig(environment.ConfigJson));
        }
        finally
        {
            _contextGate.Release();
        }
    }

    public async Task ExportAsync(Guid environmentId, string filePath, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        var context = await ContextAsync(environment, ct);
        log($"Exporting '{environment.Name}' through '{environment.HostingConnection!.Name}'.");
        await Exporter(environment).ExportAsync(context, filePath, log, ct);
    }

    private IFileSourceProvider FileSource(DeploymentEnvironment environment) =>
        registry.FindFileSource(environment.TargetTypeKey)
        ?? throw new StepFailedException($"'{environment.Name}' is not something files can be downloaded from.");

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(Guid environmentId, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        return await FileSource(environment).ListFilesAsync(await ContextAsync(environment, ct), log, ct);
    }

    public async Task<Stream> OpenFileAsync(Guid environmentId, RemoteFile file, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        return await FileSource(environment).OpenFileAsync(await ContextAsync(environment, ct), file, ct);
    }

    private IPublishProvider Publisher(DeploymentEnvironment environment) =>
        registry.FindPublish(environment.TargetTypeKey)
        ?? throw new StepFailedException($"'{environment.Name}' is not something that builds and publishes a commit itself. Use 'Deploy to environment' for it.");

    public async Task<IReadOnlyList<PublishVersion>> ListVersionsAsync(Guid environmentId, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        return await Publisher(environment).ListVersionsAsync(await ContextAsync(environment, ct), ct);
    }

    public async Task<string?> PublishAsync(Guid environmentId, PublishRequest request, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        var publisher = Publisher(environment);
        var context = await ContextAsync(environment, ct);
        var item = request.Item;
        var record = new DeploymentRecord
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            EnvironmentId = environment.Id,
            RunId = runId,
            ItemKind = item.Kind,
            ItemId = item.Id,
            ItemLabel = item.Label,
            ItemJson = CoreJson.Write(item),
            ArtifactName = request.Version,
            Status = DeploymentStatus.InProgress,
            StartedAt = DateTime.UtcNow,
        };
        db.Deployments.Add(record);
        await db.SaveChangesAsync(ct);

        DeploymentOutcome outcome;
        var gate = locks.For(environment.Id);
        var held = false;
        try
        {
            if (!gate.Wait(0, ct))
            {
                log($"Waiting for another deployment to '{environment.Name}' to finish.");
                await gate.WaitAsync(ct);
            }
            held = true;
            log($"Asking '{environment.Name}' (through '{environment.HostingConnection!.Name}') to build and publish '{item.Label}'.");
            outcome = await publisher.PublishAsync(context, request, log, ct);
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(record, false, "Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            outcome = new DeploymentOutcome(false, ex.Message);
        }
        finally
        {
            if (held) gate.Release();
        }

        await FinishAsync(record, outcome.Succeeded, outcome.Message);
        if (!outcome.Succeeded)
            throw new StepFailedException($"Publishing to '{environment.Name}' failed: {outcome.Message ?? "no reason given."}");
        return outcome.Message;
    }

    private IDataProvider Data(DeploymentEnvironment environment) =>
        registry.FindData(environment.TargetTypeKey)
        ?? throw new StepFailedException($"'{environment.Name}' is not something that holds data to query or change, such as a database.");

    public async Task<System.Text.Json.Nodes.JsonArray> QueryAsync(Guid environmentId, string query, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        return await Data(environment).QueryAsync(await ContextAsync(environment, ct), query, ct);
    }

    public async Task RunScriptAsync(Guid environmentId, string script, bool allOrNothing, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        var data = Data(environment);
        var context = await ContextAsync(environment, ct);
        log($"Running the script on '{environment.Name}' through '{environment.HostingConnection!.Name}'.");
        await ExclusivelyAsync(environment, () => data.RunScriptAsync(context, script, allOrNothing, log, ct), ct);
    }

    public async Task ReplaceWithCopyAsync(Guid environmentId, Guid fromEnvironmentId, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        var from = Environment(fromEnvironmentId);
        if (environment.Id == from.Id)
            throw new StepFailedException($"'{environment.Name}' cannot be replaced with a copy of itself.");
        var data = Data(environment);
        if (from.TargetTypeKey != environment.TargetTypeKey)
            throw new StepFailedException($"'{from.Name}' is not the same kind of thing as '{environment.Name}', so it cannot be copied over it.");
        var target = await ContextAsync(environment, ct);
        var source = await ContextAsync(from, ct);
        log($"Replacing '{environment.Name}' with a copy of '{from.Name}'.");
        await ExclusivelyAsync(environment, () => data.ReplaceWithCopyAsync(target, source, log, ct), ct);
    }

    /// <summary>One change at a time per environment, the same rule deployments follow.</summary>
    private async Task ExclusivelyAsync(DeploymentEnvironment environment, Func<Task> action, CancellationToken ct)
    {
        var gate = locks.For(environment.Id);
        if (!gate.Wait(0, ct))
        {
            log($"Waiting for another change to '{environment.Name}' to finish.");
            await gate.WaitAsync(ct);
        }
        try
        {
            await action();
        }
        catch (ProviderException ex)
        {
            throw new StepFailedException(ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<bool> HasSucceededAsync(Guid environmentId, SourceItem item, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        return db.Deployments.AnyAsync(d =>
            d.EnvironmentId == environment.Id && d.ItemKind == item.Kind && d.ItemId == item.Id &&
            d.Status == DeploymentStatus.Succeeded && !d.StandIn, ct);
    }

    public async Task<IReadOnlyList<SourceItem>> ListDeployedAsync(Guid environmentId, int limit, CancellationToken ct)
    {
        var environment = Environment(environmentId);
        var records = await db.Deployments.AsNoTracking()
            .Where(d => d.EnvironmentId == environment.Id && d.Status == DeploymentStatus.Succeeded && !d.StandIn)
            .OrderByDescending(d => d.FinishedAt)
            .Take(Math.Max(limit, 1) * 10)
            .Select(d => new { d.ItemKind, d.ItemId, d.ItemJson })
            .ToListAsync(ct);

        return [.. records
            .DistinctBy(r => (r.ItemKind, r.ItemId))
            .Take(Math.Max(limit, 1))
            .Select(r => System.Text.Json.JsonSerializer.Deserialize<SourceItem>(r.ItemJson, CoreJson.Options)!)];
    }
}
