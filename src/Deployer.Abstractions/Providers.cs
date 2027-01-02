using Deployer.Shared;

namespace Deployer.Abstractions;

/// <summary>A decrypted credential, handed to a provider for the duration of one call.</summary>
public sealed record ResolvedCredential(string TypeKey, IReadOnlyDictionary<string, string?> Values)
{
    public string? Get(string key) => Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
}

/// <summary>The stored configuration of one source or hosting connection, plus its credential (null = anonymous).</summary>
public sealed record ProviderContext(IReadOnlyDictionary<string, string?> Config, ResolvedCredential? Credential)
{
    public string? Get(string key) => Config.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    public string Require(string key) => Get(key) ?? throw new ProviderException($"'{key}' is not configured.");
}

public sealed record ProviderTestResult(bool Ok, string Message);

/// <summary>A failure whose message is safe and useful to show to the user as-is.</summary>
public class ProviderException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Declares a kind of credential and the fields it needs. Providers interpret the values.</summary>
public interface ICredentialType
{
    CredentialTypeDescriptor Descriptor { get; }
}

/// <summary>
/// A place code, builds and releases come from. Implemented once per hosting service, in its own
/// Deployer.Providers.* project. Nothing outside that project may know which service it is.
/// </summary>
public interface ISourceProvider
{
    ProviderDescriptor Descriptor { get; }

    /// <summary>A short human-readable name for a configured source, for lists.</summary>
    string Summarize(IReadOnlyDictionary<string, string?> config);

    Task<IReadOnlyList<SourceItem>> ListReleasesAsync(ProviderContext context, SourceQuery query, CancellationToken ct);
    Task<IReadOnlyList<SourceItem>> ListBuildsAsync(ProviderContext context, SourceQuery query, CancellationToken ct);
    Task<IReadOnlyList<SourceItem>> ListTagsAsync(ProviderContext context, SourceQuery query, CancellationToken ct);

    /// <summary>
    /// Changes that were merged (pull requests, merge requests), most recently merged first;
    /// <see cref="SourceQuery.Branch"/> is the branch they were merged into. Each carries the code as it was
    /// right after the merge, as an artifact.
    /// </summary>
    Task<IReadOnlyList<SourceItem>> ListMergesAsync(ProviderContext context, SourceQuery query, CancellationToken ct);

    /// <summary>Opens an artifact that one of the List methods returned.</summary>
    Task<Stream> OpenArtifactAsync(ProviderContext context, SourceArtifact artifact, CancellationToken ct);

    Task<ProviderTestResult> TestAsync(ProviderContext context, CancellationToken ct);

    /// <summary>The repository's branches, for fields that filter by branch.</summary>
    Task<IReadOnlyList<FieldOption>> ListBranchesAsync(ProviderContext context, CancellationToken ct);

    /// <summary>
    /// Live choices for one of the descriptor's fields marked Lookup, given what is filled in so far
    /// (context.Config) and the chosen credential. Label each option with the name a person knows it by.
    /// </summary>
    Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext context, string fieldKey, CancellationToken ct);
}

/// <summary>What a deployment provider is asked to deploy. The file is already on local disk.</summary>
public sealed record DeploymentPackage(SourceItem Item, SourceArtifact Artifact, string FilePath);

public sealed record DeploymentOutcome(bool Succeeded, string? Message = null);

/// <summary>
/// A hosting service that can be connected to: an account, subscription or cluster, and how to sign in to
/// it. A connection is configured once and shared by every environment that deploys through it.
/// Implemented in a Deployer.Providers.* project.
/// </summary>
public interface IHostingProvider
{
    /// <summary>The settings and credential types of one connection.</summary>
    ProviderDescriptor Descriptor { get; }

    /// <summary>A short human-readable description of a configured connection, for lists.</summary>
    string Summarize(IReadOnlyDictionary<string, string?> config);

    /// <summary>Checks that the connection's settings and credential work.</summary>
    Task<ProviderTestResult> TestAsync(ProviderContext connection, CancellationToken ct);

    /// <summary>Live choices for one of the connection fields marked Lookup (e.g. the accounts the credential can see).</summary>
    Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext connection, string fieldKey, CancellationToken ct);
}

/// <summary>Where a deployment goes: the hosting connection, plus the environment's own target settings.</summary>
public sealed record DeploymentContext(ProviderContext Connection, IReadOnlyDictionary<string, string?> Target)
{
    public string? Get(string key) => Target.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    public string Require(string key) => Get(key) ?? throw new ProviderException($"'{key}' is not configured.");
}

/// <summary>
/// One kind of deployment target within a hosting provider (a hosting provider usually has several, one
/// per service it offers). It declares only the settings that differ per environment; account details and
/// sign-in come from the hosting connection. Implemented in the hosting provider's project.
/// </summary>
/// <summary>
/// Optional second half of a target type: its content can be saved to a file (a database to a backup file,
/// for example). Registered beside the <see cref="IDeploymentProvider"/> with the same key. What kind of file
/// it is, and how it is made, is the provider's business; the "Export to file" step only names where it goes.
/// </summary>
public interface IExportProvider
{
    /// <summary>The key of the target type this exports.</summary>
    string TargetTypeKey { get; }

    /// <summary>The ending of the files it writes, with the dot (".bacpac").</summary>
    string FileExtension { get; }

    /// <summary>Writes the export to <paramref name="filePath"/>, a file that does not exist yet.</summary>
    Task ExportAsync(DeploymentContext context, string filePath, Action<string> log, CancellationToken ct);
}

/// <summary>
/// Optional second half of a target type: it builds what it publishes itself, from a commit, instead of
/// being handed a finished package (an app store that builds and signs on a machine of its own, for
/// example). Registered beside the <see cref="IDeploymentProvider"/> with the same key. Deployer only says
/// which commit, as which version, and passes on a secret typed for the run when the target needs one; how
/// it is built, checked and signed is the target's business, and Deployer never holds the result.
/// </summary>
public interface IPublishProvider
{
    /// <summary>The key of the target type this publishes to.</summary>
    string TargetTypeKey { get; }

    /// <summary>The versions the next release can be given, for someone to choose from. Empty when the target decides alone.</summary>
    Task<IReadOnlyList<PublishVersion>> ListVersionsAsync(DeploymentContext context, CancellationToken ct);

    /// <param name="log">Call with progress lines; they appear in the run log. Call it from the awaiting flow only.</param>
    Task<DeploymentOutcome> PublishAsync(DeploymentContext context, PublishRequest request, Action<string> log, CancellationToken ct);
}

/// <param name="Id">What is handed back in <see cref="PublishRequest.Version"/> when this one is chosen.</param>
public sealed record PublishVersion(string Id, string Label, string? Description = null);

/// <param name="Item">What to publish; its commit is what gets built.</param>
/// <param name="Version">The <see cref="PublishVersion.Id"/> that was chosen, if any.</param>
/// <param name="Secret">A secret typed for this run (a signing password, say), if the operation asks for one. Never log or store it.</param>
public sealed record PublishRequest(SourceItem Item, string? Version, string? Secret);

/// <summary>
/// Optional second half of a target type: it holds data that can be asked questions and changed by scripts
/// (a database, for example). Registered beside the <see cref="IDeploymentProvider"/> with the same key.
/// What the queries and scripts say is the operation's business: they come from files, usually ones the
/// project's own builds carry. The provider only runs them.
/// </summary>
public interface IDataProvider
{
    /// <summary>The key of the target type whose data this is.</summary>
    string TargetTypeKey { get; }

    /// <summary>
    /// The rows a query returns, each an object of column name to value. Whatever the query does must be
    /// undone before this returns, and the call must fail when it could not be: asking never changes
    /// anything. The sure way to have that is a login that may only read.
    /// </summary>
    Task<System.Text.Json.Nodes.JsonArray> QueryAsync(DeploymentContext context, string query, CancellationToken ct);

    /// <summary>
    /// Runs a script that may change the data. Messages the script prints go to <paramref name="log"/>.
    /// With <paramref name="allOrNothing"/>, nothing the script did may be kept when any part of it fails;
    /// a provider that cannot promise that must refuse.
    /// </summary>
    Task RunScriptAsync(DeploymentContext context, string script, bool allOrNothing, Action<string> log, CancellationToken ct);

    /// <summary>
    /// Replaces everything <paramref name="target"/> holds with a copy of what <paramref name="source"/>
    /// holds. Must refuse unless the target's own settings say it may be replaced, and should leave the
    /// target as it was when the copy cannot be made.
    /// </summary>
    Task ReplaceWithCopyAsync(DeploymentContext target, DeploymentContext source, Action<string> log, CancellationToken ct);
}

/// <summary>A file held by an environment: its path there (folders separated by /), size and time.</summary>
public sealed record RemoteFile(string Path, long Size, DateTime? ModifiedUtc);

/// <summary>
/// Optional second half of a target type: it holds files that can be listed and downloaded (a storage
/// account, for example). Registered beside the <see cref="IDeploymentProvider"/> with the same key. Which
/// files to fetch and where to put them is the step's business, not the provider's.
/// </summary>
public interface IFileSourceProvider
{
    /// <summary>The key of the target type whose files these are.</summary>
    string TargetTypeKey { get; }

    Task<IReadOnlyList<RemoteFile>> ListFilesAsync(DeploymentContext context, Action<string> log, CancellationToken ct);

    Task<Stream> OpenFileAsync(DeploymentContext context, RemoteFile file, CancellationToken ct);
}

public interface IDeploymentProvider
{
    TargetTypeDescriptor Descriptor { get; }

    /// <summary>A short human-readable name for an environment's target, for lists.</summary>
    string Summarize(IReadOnlyDictionary<string, string?> target);

    /// <param name="log">Call with progress lines; they appear in the run log. Call it from the awaiting flow only.</param>
    Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct);

    /// <summary>Checks that the target exists and can be reached through the connection. Must not deploy.</summary>
    Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct);

    /// <summary>
    /// Live choices for one of the target fields marked Lookup, listed through the hosting connection and
    /// narrowed by the target fields filled in so far (context.Target).
    /// </summary>
    Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct);
}
