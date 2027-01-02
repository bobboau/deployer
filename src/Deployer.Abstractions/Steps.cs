using System.Text.Json.Nodes;
using Deployer.Shared;

namespace Deployer.Abstractions;

/// <summary>
/// One kind of action an operation can contain. Steps are the unit of behaviour in this application:
/// a new capability is a new step type, never a special case in the engine, the API or the UI.
/// </summary>
public interface IOperationStep
{
    StepTypeDescriptor Descriptor { get; }

    /// <summary>
    /// Runs the step. A step that needs the user returns <see cref="StepResult.AwaitInput"/>; the engine
    /// pauses the run and calls this again, with <see cref="IStepContext.Input"/> set, once they answer.
    /// </summary>
    Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct);

    /// <summary>Live choices for one of the step's fields marked Lookup, while the operation is being edited.</summary>
    Task<IReadOnlyList<FieldOption>> LookupAsync(IStepLookupContext context, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([]);
}

/// <summary>What a step can draw on to offer choices at design time: no run exists yet.</summary>
public interface IStepLookupContext
{
    /// <summary>The step's values as typed so far. References are not resolved: nothing has run.</summary>
    IReadOnlyDictionary<string, string?> Values { get; }
    /// <summary>The project's source as currently configured.</summary>
    ISourceAccess Source { get; }
}

public abstract record StepResult
{
    private StepResult() { }

    /// <param name="Output">Stored under the step's name for later steps to reference.</param>
    /// <param name="Summary">Short text shown next to the step in the run view.</param>
    public sealed record Completed(JsonNode? Output = null, string? Summary = null) : StepResult;

    public sealed record AwaitInput(PendingInput Input) : StepResult;
}

/// <summary>A step failure whose message is shown to the user as the reason the run failed.</summary>
public class StepFailedException(string message) : Exception(message);

public interface IStepContext
{
    Guid RunId { get; }
    IStepConfig Config { get; }
    /// <summary>The user's answer when the step is resumed after <see cref="StepResult.AwaitInput"/>; otherwise null.</summary>
    string? Input { get; }
    void Log(string message);
    /// <summary>The project's source, whichever provider that is.</summary>
    ISourceAccess Source { get; }
    /// <summary>The project's deployment environments, whichever providers they use.</summary>
    IDeploymentAccess Deployments { get; }
    /// <summary>The server's file area: the only folder steps may read and write files in.</summary>
    IFileAccess Files { get; }
    /// <summary>Secrets typed during this run, which exist in the server's memory only.</summary>
    ISecretAccess Secrets { get; }
}

/// <summary>
/// Secrets someone typed into a prompt of this run (<see cref="InputKind.Secret"/>). They are held in the
/// server's memory until the run ends and are never written to the database, the run log or the API. A
/// step that asks for one returns <see cref="Keep"/> as its output; what later steps can refer to is only
/// that reference, and the step that needs the secret itself calls <see cref="Reveal"/>.
/// </summary>
public interface ISecretAccess
{
    /// <summary>Holds a secret for the rest of the run and returns the reference to hand on as a step's output.</summary>
    JsonNode Keep(string value);

    /// <summary>
    /// The secret a reference stands for. Fails the step when the value is not such a reference, or the
    /// secret is gone (the server restarted since it was typed): the run then has to be started again.
    /// </summary>
    string Reveal(JsonNode? reference);
}

/// <summary>
/// The file area is one folder on the server ("Files:Root"). Steps name files by their path inside it, so an
/// operation can never reach the rest of the server's disk.
/// </summary>
public interface IFileAccess
{
    /// <summary>The full path of a path inside the file area. Fails the step if it would lead outside.</summary>
    string Resolve(string path);

    /// <summary>What a step returns for a file: its path inside the file area, name, size and time.</summary>
    JsonNode Describe(string fullPath);
}

/// <summary>The step's configured values, with <c>${step.path}</c> references to earlier outputs resolved.</summary>
public interface IStepConfig
{
    /// <summary>True when something was typed for the key, whatever it resolves to.</summary>
    bool Has(string key);
    /// <summary>
    /// What a value that must be exactly one reference refers to. Fails the step when the reference leads
    /// nowhere (a misspelt property, say), so that a decision is never made on a mistake. Null only when the
    /// value it names is empty or the step it names had no output.
    /// </summary>
    System.Text.Json.Nodes.JsonNode? GetReference(string key);
    /// <summary>The value as text, references interpolated. Null when blank.</summary>
    string? GetString(string key);
    string RequireString(string key);
    bool GetBool(string key, bool fallback = false);
    int GetInt(string key, int fallback);
    /// <summary>The value as JSON. A value that is exactly one reference yields the referenced node itself.</summary>
    JsonNode? GetValue(string key);
    /// <summary>The referenced value as a <see cref="SourceItem"/>; fails clearly when it is not one.</summary>
    SourceItem RequireItem(string key);
    Guid RequireEnvironment(string key);
    /// <summary>A path inside the file area: typed, or the result of a step that produced a file.</summary>
    string RequireFile(string key);
}

public interface ISourceAccess
{
    Task<IReadOnlyList<SourceItem>> ListReleasesAsync(SourceQuery query, CancellationToken ct);
    Task<IReadOnlyList<SourceItem>> ListBuildsAsync(SourceQuery query, CancellationToken ct);
    Task<IReadOnlyList<SourceItem>> ListTagsAsync(SourceQuery query, CancellationToken ct);
    Task<IReadOnlyList<SourceItem>> ListMergesAsync(SourceQuery query, CancellationToken ct);
    Task<IReadOnlyList<FieldOption>> ListBranchesAsync(CancellationToken ct);
    /// <summary>Opens an artifact of an item that one of the List methods returned.</summary>
    Task<Stream> OpenArtifactAsync(SourceArtifact artifact, CancellationToken ct);
}

public sealed record DeployRequest
{
    public required Guid EnvironmentId { get; init; }
    public required SourceItem Item { get; init; }
    /// <summary>Name or * wildcard pattern choosing one of the item's artifacts. Optional when it has exactly one.</summary>
    public string? ArtifactPattern { get; init; }
    /// <summary>When the artifact is an archive holding exactly one archive, deploy the inner one.</summary>
    public bool UnwrapInnerArchive { get; init; }
    /// <summary>
    /// True for something that only stands in for a while (a maintenance page). It is deployed and recorded
    /// like anything else, but marked: it shows as what is there now, and the item does not count as deployed.
    /// </summary>
    public bool StandIn { get; init; }
}

public interface IDeploymentAccess
{
    string EnvironmentName(Guid environmentId);
    /// <summary>Downloads the artifact, deploys it and records the result. Throws <see cref="StepFailedException"/> on failure.</summary>
    Task DeployAsync(DeployRequest request, CancellationToken ct);
    /// <summary>True when this item has been deployed successfully to the environment before.</summary>
    /// <summary>The ending of the file an export of this environment is; fails the step if it cannot be exported.</summary>
    string ExportExtension(Guid environmentId);
    /// <summary>Saves the environment's content to a file (a full path that does not exist yet).</summary>
    Task ExportAsync(Guid environmentId, string filePath, CancellationToken ct);
    /// <summary>The files an environment holds; fails the step if it is not a kind that holds files.</summary>
    Task<IReadOnlyList<RemoteFile>> ListFilesAsync(Guid environmentId, CancellationToken ct);
    Task<Stream> OpenFileAsync(Guid environmentId, RemoteFile file, CancellationToken ct);
    Task<bool> HasSucceededAsync(Guid environmentId, SourceItem item, CancellationToken ct);
    /// <summary>The versions the environment's next release can be given; fails the step if it does not build what it publishes.</summary>
    Task<IReadOnlyList<PublishVersion>> ListVersionsAsync(Guid environmentId, CancellationToken ct);
    /// <summary>Has the environment build and publish the item's commit, and records the result. Throws <see cref="StepFailedException"/> on failure.</summary>
    Task<string?> PublishAsync(Guid environmentId, PublishRequest request, CancellationToken ct);
    /// <summary>Items successfully deployed to the environment, most recent first, each once.</summary>
    Task<IReadOnlyList<SourceItem>> ListDeployedAsync(Guid environmentId, int limit, CancellationToken ct);
    /// <summary>The rows a query returns from an environment that holds data; nothing the query does is kept. Fails the step if the environment is not that kind.</summary>
    Task<JsonArray> QueryAsync(Guid environmentId, string query, CancellationToken ct);
    /// <summary>Runs a script that changes an environment that holds data. Throws <see cref="StepFailedException"/> on failure.</summary>
    Task RunScriptAsync(Guid environmentId, string script, bool allOrNothing, CancellationToken ct);
    /// <summary>Replaces what one environment holds with a copy of what another of the same kind holds.</summary>
    Task ReplaceWithCopyAsync(Guid environmentId, Guid fromEnvironmentId, CancellationToken ct);
}
