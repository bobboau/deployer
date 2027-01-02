using System.Text;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Tests;

// Stand-ins for provider modules. That the engine can be tested end to end with these is itself the
// point: nothing in Core depends on a real code host or cloud.

public sealed class FakeCredentialType : ICredentialType
{
    public CredentialTypeDescriptor Descriptor { get; } = new()
    {
        Key = "fake-credential",
        DisplayName = "Fake credential",
        Fields =
        [
            new() { Key = "account", Label = "Account", Required = true },
            new() { Key = "password", Label = "Password", Kind = FieldKind.Secret, Required = true },
        ],
    };
}

public sealed class FakeSource : ISourceProvider
{
    public List<SourceItem> Builds { get; } =
    [
        Build("101", "abc111"),
        Build("102", "abc222"),
    ];

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = "fake-source",
        DisplayName = "Fake source",
        AllowsAnonymous = true,
        CredentialTypeKeys = ["fake-credential"],
        Fields = [new() { Key = "repository", Label = "Repository", Required = true }],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) => config.GetValueOrDefault("repository") ?? "";

    public Task<IReadOnlyList<SourceItem>> ListReleasesAsync(ProviderContext context, SourceQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SourceItem>>([]);

    public Task<IReadOnlyList<SourceItem>> ListBuildsAsync(ProviderContext context, SourceQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SourceItem>>([.. Builds.Where(b => query.CommitSha is null || b.CommitSha == query.CommitSha)]);

    public Task<IReadOnlyList<SourceItem>> ListTagsAsync(ProviderContext context, SourceQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SourceItem>>([]);

    public List<SourceItem> Merges { get; } = [];

    public Task<IReadOnlyList<SourceItem>> ListMergesAsync(ProviderContext context, SourceQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SourceItem>>([.. Merges.Where(m => query.Branch is null || m.Branch == query.Branch)]);

    /// <summary>What an artifact holds, by id, when it is more than the usual line of text (a zip, say).</summary>
    public Dictionary<string, byte[]> ArtifactBytes { get; } = [];

    public Task<Stream> OpenArtifactAsync(ProviderContext context, SourceArtifact artifact, CancellationToken ct) =>
        Task.FromResult<Stream>(new MemoryStream(ArtifactBytes.GetValueOrDefault(artifact.Id) ?? Encoding.UTF8.GetBytes($"contents of {artifact.Id}")));

    public Task<ProviderTestResult> TestAsync(ProviderContext context, CancellationToken ct) =>
        Task.FromResult(new ProviderTestResult(true, "ok"));

    public Task<IReadOnlyList<FieldOption>> ListBranchesAsync(ProviderContext context, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([new("main", "main"), new("release", "release")]);

    public Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext context, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([]);

    private static SourceItem Build(string id, string commit) => new()
    {
        Kind = SourceItemKinds.Build,
        Id = id,
        Label = $"Build {id}",
        CommitSha = commit,
        Artifacts = [new SourceArtifact($"artifact-{id}", "app.zip", "fake")],
    };
}

public sealed class FakeHosting : IHostingProvider
{
    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = "fake-host",
        DisplayName = "Fake host",
        CredentialTypeKeys = ["fake-credential"],
        Fields = [new() { Key = "account", Label = "Account", Required = true }],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) => config.GetValueOrDefault("account") ?? "";

    public Task<ProviderTestResult> TestAsync(ProviderContext connection, CancellationToken ct) =>
        Task.FromResult(new ProviderTestResult(true, "ok"));

    public Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext connection, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([]);
}

public sealed class FakeTarget : IDeploymentProvider
{
    /// <summary>What was deployed, as (target, file contents), in order.</summary>
    public List<(string Target, string Contents)> Deployed { get; } = [];
    public ResolvedCredential? LastCredential { get; private set; }
    /// <summary>The account of the hosting connection the last deployment went through.</summary>
    public string? LastAccount { get; private set; }
    public bool Fail { get; set; }

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = "fake-target",
        DisplayName = "Fake target",
        HostingProviderKey = "fake-host",
        Fields =
        [
            new() { Key = "region", Label = "Region" },
            new() { Key = "target", Label = "Target", Required = true, Lookup = true, DependsOn = ["region"] },
            new() { Key = "replaceable", Label = "May be replaced", Kind = FieldKind.Boolean },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) => config.GetValueOrDefault("target") ?? "";

    public async Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct)
    {
        LastCredential = context.Connection.Credential;
        LastAccount = context.Connection.Get("account");
        if (Fail) return new DeploymentOutcome(false, "the target said no");
        log("fake deploying");
        Deployed.Add((context.Require("target"), await File.ReadAllTextAsync(package.FilePath, ct)));
        return new DeploymentOutcome(true);
    }

    public Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct) =>
        Task.FromResult(new ProviderTestResult(true, $"{context.Connection.Get("account")}/{context.Get("target")}"));

    /// <summary>Targets are listed through the connection's account, narrowed by the region typed so far.</summary>
    public Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>(
        [
            new($"{context.Get("region")}-1", $"First app of {context.Connection.Get("account")}", context.Get("region")),
        ]);
}

/// <summary>Makes the fake target exportable: the export is a small text file naming the target.</summary>
public sealed class FakeExport : IExportProvider
{
    public string TargetTypeKey => "fake-target";
    public string FileExtension => ".dump";

    public Task ExportAsync(DeploymentContext context, string filePath, Action<string> log, CancellationToken ct)
    {
        if (context.Get("target") == "broken")
        {
            File.WriteAllText(filePath, "half");
            throw new ProviderException("The export broke half way.");
        }
        File.WriteAllText(filePath, $"export of {context.Get("target")} for {context.Connection.Get("account")}");
        return Task.CompletedTask;
    }
}

/// <summary>Makes the fake target hold files that can be downloaded.</summary>
public sealed class FakeFiles : IFileSourceProvider
{
    public Dictionary<string, (string Contents, DateTime Modified)> Files { get; } = [];
    public List<string> Opened { get; } = [];
    public string TargetTypeKey => "fake-target";

    public Task<IReadOnlyList<RemoteFile>> ListFilesAsync(DeploymentContext context, Action<string> log, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([.. Files.Select(f => new RemoteFile(f.Key, f.Value.Contents.Length, f.Value.Modified))]);

    public Task<Stream> OpenFileAsync(DeploymentContext context, RemoteFile file, CancellationToken ct)
    {
        lock (Opened) Opened.Add(file.Path);
        return Task.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Files[file.Path].Contents)));
    }
}

/// <summary>A step that needs a secret typed during the run, and carelessly writes it to the log.</summary>
public sealed class FakeSecretUser : IOperationStep
{
    public List<string> Seen { get; } = [];

    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "fake.use-secret", DisplayName = "Use a secret", Category = "Test",
        Fields = [new() { Key = "secret", Label = "Secret", Kind = FieldKind.Expression, Required = true }],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var secret = context.Secrets.Reveal(context.Config.GetValue("secret"));
        Seen.Add(secret);
        context.Log($"Signing with {secret}");
        return Task.FromResult<StepResult>(new StepResult.Completed(Summary: $"Signed with {secret}"));
    }
}

/// <summary>Makes the fake target one that builds what it publishes, and remembers what it was asked.</summary>
public sealed class FakePublisher : IPublishProvider
{
    public string TargetTypeKey => "fake-target";
    public List<(string Target, string Commit, string? Version, string? Secret)> Published { get; } = [];

    public Task<IReadOnlyList<PublishVersion>> ListVersionsAsync(DeploymentContext context, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PublishVersion>>([new("patch", "1.0.1 (patch)", "after 1.0.0"), new("minor", "1.1.0 (minor)", "after 1.0.0")]);

    public Task<DeploymentOutcome> PublishAsync(DeploymentContext context, PublishRequest request, Action<string> log, CancellationToken ct)
    {
        if (request.Secret != "correct horse") return Task.FromResult(new DeploymentOutcome(false, "the password doesn't open the keystore"));
        log($"Building {request.Item.CommitSha} with {request.Secret}");
        Published.Add((context.Get("target") ?? "", request.Item.CommitSha ?? "", request.Version, request.Secret));
        return Task.FromResult(new DeploymentOutcome(true, $"Published as {request.Version}"));
    }
}

/// <summary>Makes the fake target hold data: each target is a list of the scripts run on it, which a copy takes along.</summary>
public sealed class FakeData : IDataProvider
{
    public string TargetTypeKey => "fake-target";
    /// <summary>The scripts run on each target, in order.</summary>
    public Dictionary<string, List<string>> Scripts { get; } = [];
    /// <summary>Everything that was done, in order: "query stg", "script stg", "copy prod to stg".</summary>
    public List<string> Done { get; } = [];
    /// <summary>What a query returns, given the target and the query's text. Default: one row counting the scripts run.</summary>
    public Func<string, string, System.Text.Json.Nodes.JsonArray>? Answer { get; set; }

    private List<string> On(string target) => Scripts.TryGetValue(target, out var list) ? list : Scripts[target] = [];

    public Task<System.Text.Json.Nodes.JsonArray> QueryAsync(DeploymentContext context, string query, CancellationToken ct)
    {
        var target = context.Require("target");
        Done.Add($"query {target}");
        return Task.FromResult(Answer?.Invoke(target, query)
            ?? new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["scripts"] = On(target).Count }));
    }

    /// <summary>Whether each script run was asked to be all or nothing, in order.</summary>
    public List<bool> AllOrNothing { get; } = [];

    public Task RunScriptAsync(DeploymentContext context, string script, bool allOrNothing, Action<string> log, CancellationToken ct)
    {
        AllOrNothing.Add(allOrNothing);
        var target = context.Require("target");
        if (script.Contains("FAIL")) throw new ProviderException("The script said FAIL.");
        log($"ran on {target}");
        Done.Add($"script {target}");
        On(target).Add(script);
        return Task.CompletedTask;
    }

    public Task ReplaceWithCopyAsync(DeploymentContext target, DeploymentContext source, Action<string> log, CancellationToken ct)
    {
        if (target.Get("replaceable") != "true") throw new ProviderException($"'{target.Get("target")}' may not be replaced.");
        Done.Add($"copy {source.Require("target")} to {target.Require("target")}");
        Scripts[target.Require("target")] = [.. On(source.Require("target"))];
        return Task.CompletedTask;
    }
}
