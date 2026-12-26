using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Deployer.Abstractions;
using Deployer.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Providers.FDroid;

/// <summary>
/// Publishing Android apps to an F-Droid repository through the F-Droid publisher that runs on the same
/// server under an account of its own. The publisher fetches the commit, builds it in a throwaway sandbox,
/// checks and signs the APK and updates the repository; it holds the signing keys and Deployer cannot read
/// them. Deployer asks over the publisher's Unix socket: which app, which commit, which version, and the
/// signing password someone typed for this run. Nothing built ever comes back.
/// </summary>
public static class FDroidModule
{
    public static IServiceCollection AddFDroidProviders(this IServiceCollection services)
    {
        services.AddSingleton<IHostingProvider, FDroidPublisherHosting>();
        services.AddSingleton<FDroidAppProvider>();
        services.AddSingleton<IDeploymentProvider>(s => s.GetRequiredService<FDroidAppProvider>());
        services.AddSingleton<IPublishProvider>(s => s.GetRequiredService<FDroidAppProvider>());
        return services;
    }
}

/// <summary>One request to the publisher: a line of JSON out, lines of JSON back.</summary>
internal static class PublisherSocket
{
    public const string Field = "socket";
    public const string DefaultPath = "/run/fdroid-publisher/publish.sock";

    public static string PathOf(ProviderContext connection)
    {
        var path = connection.Get(Field) ?? DefaultPath;
        if (!Path.IsPathFullyQualified(path)) throw new ProviderException("The publisher's socket must be a full path.");
        return path;
    }

    public static async IAsyncEnumerable<JsonObject> AskAsync(
        ProviderContext connection, JsonObject request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var path = PathOf(connection);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
        }
        catch (SocketException ex)
        {
            throw new ProviderException($"The F-Droid publisher does not answer at {path} ({ex.Message}). Is it installed and running on this server?");
        }
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var line = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
        try
        {
            await stream.WriteAsync(line, ct);
        }
        finally
        {
            Array.Clear(line); // it may hold the signing password
        }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } answer)
        {
            if (answer.Length == 0) continue;
            JsonObject? parsed;
            try
            {
                parsed = JsonNode.Parse(answer) as JsonObject;
            }
            catch (JsonException)
            {
                parsed = null;
            }
            yield return parsed ?? throw new ProviderException("The F-Droid publisher sent something that is not an answer.");
        }
    }

    public static async Task<JsonObject> AskOnceAsync(ProviderContext connection, string op, CancellationToken ct)
    {
        await foreach (var answer in AskAsync(connection, new JsonObject { ["op"] = op }, ct))
        {
            if (answer["ok"]?.GetValue<bool>() != true)
                throw new ProviderException($"The F-Droid publisher refused: {Text(answer, "error") ?? "no reason given"}.");
            return answer;
        }
        throw new ProviderException("The F-Droid publisher closed the connection without answering.");
    }

    public static string? Text(JsonNode? node, string property) =>
        node?[property] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

public sealed class FDroidPublisherHosting : IHostingProvider
{
    public const string Key = "fdroid-publisher";

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "F-Droid publisher on this server",
        Description = "The publisher that builds, signs and publishes Android apps on the server Deployer runs on. "
                      + "It keeps the signing keys under its own account; Deployer needs no credential, only to be "
                      + "one of the accounts the publisher answers.",
        AllowsAnonymous = true,
        Fields =
        [
            new()
            {
                Key = PublisherSocket.Field, Label = "Publisher's socket", Placeholder = PublisherSocket.DefaultPath,
                Help = $"Where the publisher listens. Leave blank for {PublisherSocket.DefaultPath}.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) =>
        string.IsNullOrWhiteSpace(config.GetValueOrDefault(PublisherSocket.Field)) ? PublisherSocket.DefaultPath : config[PublisherSocket.Field]!.Trim();

    public async Task<ProviderTestResult> TestAsync(ProviderContext connection, CancellationToken ct)
    {
        var status = await PublisherSocket.AskOnceAsync(connection, "status", ct);
        if (status["ready"]?.GetValue<bool>() != true)
            return new ProviderTestResult(false, "The publisher answers, but has no keystore yet: run its setup on the server first.");
        return new ProviderTestResult(true,
            $"The publisher answers. Repository: {PublisherSocket.Text(status, "repo_url")}; its fingerprint: {PublisherSocket.Text(status, "fingerprint")?.ToUpperInvariant()}.");
    }

    public Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext connection, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([]);
}

public sealed partial class FDroidAppProvider : IDeploymentProvider, IPublishProvider
{
    public const string Key = "fdroid-app";
    private const string App = "app", AppName = "appName", CreateKey = "createKey";

    public string TargetTypeKey => Key;

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "App in the F-Droid repository",
        HostingProviderKey = FDroidPublisherHosting.Key,
        Description = "An Android app the publisher builds from its repository, signs and adds to the F-Droid "
                      + "repository. Publish to it with 'Build and publish a commit'; there is no package to hand over.",
        Fields =
        [
            new()
            {
                Key = App, Label = "App", Required = true, Lookup = true, StoreLabelAs = AppName,
                Help = "The app's repository, from those the publisher can see with the topic it looks for.",
            },
            new()
            {
                Key = CreateKey, Label = "Create the app's signing key if it has none", Kind = FieldKind.Boolean,
                Help = "Needed for an app's first release only. Turn it off again afterwards: a missing key then stops the publish instead of quietly making a new one.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> target) =>
        target.GetValueOrDefault(AppName) is { Length: > 0 } name ? $"{name} ({target.GetValueOrDefault(App)})" : target.GetValueOrDefault(App) ?? "";

    private static async Task<List<JsonObject>> AppsAsync(ProviderContext connection, CancellationToken ct) =>
        [.. ((await PublisherSocket.AskOnceAsync(connection, "apps", ct))["apps"] as JsonArray ?? []).OfType<JsonObject>()];

    private static async Task<JsonObject> AppAsync(DeploymentContext context, CancellationToken ct)
    {
        var repo = context.Require(App);
        var app = (await AppsAsync(context.Connection, ct)).FirstOrDefault(a => PublisherSocket.Text(a, "repo") == repo)
                  ?? throw new ProviderException($"The publisher does not list {repo} as an app. Does the repository still carry the topic, and can the publisher see it?");
        if (PublisherSocket.Text(app, "error") is { } error) throw new ProviderException($"{repo}: {error}");
        return app;
    }

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct)
    {
        if (fieldKey != App) return [];
        return [.. (await AppsAsync(context.Connection, ct)).Select(a => new FieldOption(
            PublisherSocket.Text(a, "repo") ?? "",
            PublisherSocket.Text(a, "name") ?? PublisherSocket.Text(a, "repo") ?? "",
            PublisherSocket.Text(a, "error") is { } error
                ? $"{PublisherSocket.Text(a, "repo")} · cannot be published: {error}"
                : $"{PublisherSocket.Text(a, "repo")} · {PublisherSocket.Text(a, "application_id")} · "
                  + (PublisherSocket.Text(a, "last_version") is { } last ? $"last published {last}" : "never published")))];
    }

    public async Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct)
    {
        var app = await AppAsync(context, ct);
        return new ProviderTestResult(true,
            $"{PublisherSocket.Text(app, "name")} ({PublisherSocket.Text(app, "application_id")}) can be published from {PublisherSocket.Text(app, "branch")}; "
            + (PublisherSocket.Text(app, "last_version") is { } last ? $"last published as {last}." : "it has not been published yet."));
    }

    public Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct) =>
        Task.FromResult(new DeploymentOutcome(false,
            "The publisher builds the app from its source itself and takes no package. Use the step 'Build and publish a commit' for this environment."));

    public async Task<IReadOnlyList<PublishVersion>> ListVersionsAsync(DeploymentContext context, CancellationToken ct)
    {
        var app = await AppAsync(context, ct);
        var last = PublisherSocket.Text(app, "last_version");
        var next = app["next"] as JsonObject ?? throw new ProviderException("The publisher did not say which versions are next.");
        var kinds = new[] { ("patch", "a fix"), ("minor", "something new"), ("major", "a change that breaks something") };
        return [.. kinds
            .Select(k => (Kind: k.Item1, What: k.Item2, Version: PublisherSocket.Text(next, k.Item1)))
            .Where(k => k.Version is not null)
            .GroupBy(k => k.Version).Select(g => g.First()) // a first release offers the same number twice
            .Select(k => new PublishVersion(k.Kind,
                last is null && k.Kind == "patch" ? $"{k.Version} (first release)" : $"{k.Version} ({k.Kind}: {k.What})",
                last is null ? "nothing published yet" : $"after {last}"))];
    }

    public async Task<DeploymentOutcome> PublishAsync(DeploymentContext context, PublishRequest request, Action<string> log, CancellationToken ct)
    {
        var commit = request.Item.CommitSha?.Trim().ToLowerInvariant() ?? "";
        if (!FullCommit().IsMatch(commit))
            return new DeploymentOutcome(false, $"'{request.Item.Label}' does not name a full commit, so the publisher cannot be told exactly what to build.");
        if (request.Version is not ("patch" or "minor" or "major"))
            return new DeploymentOutcome(false, "Choose the version first: add 'Fetch the versions a release can get' and a 'Choose from a list' step, and refer to the choice in 'Version'.");
        if (string.IsNullOrEmpty(request.Secret))
            return new DeploymentOutcome(false, "The publisher needs the signing password: add an 'Ask for a secret' step and refer to it in 'Secret'.");

        var ask = new JsonObject
        {
            ["op"] = "publish", ["repo"] = context.Require(App), ["commit"] = commit, ["kind"] = request.Version,
            ["password"] = request.Secret, ["create_key"] = context.Get(CreateKey) == "true",
        };
        log($"Commit {commit[..12]} of {context.Require(App)}. A publish that has started finishes even if this run is cancelled.");
        await foreach (var answer in PublisherSocket.AskAsync(context.Connection, ask, ct))
        {
            if (PublisherSocket.Text(answer, "log") is { } line)
            {
                log(line);
            }
            else if (answer["step"] is not null)
            {
                var detail = PublisherSocket.Text(answer, "detail");
                var state = PublisherSocket.Text(answer, "state");
                if (state != "running" || !string.IsNullOrEmpty(detail))
                    log($"== {PublisherSocket.Text(answer, "name")}: {state}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
                else
                    log($"== {PublisherSocket.Text(answer, "name")}");
            }
            else if (answer["done"] is not null || answer["ok"] is not null)
            {
                return answer["ok"]?.GetValue<bool>() == true
                    ? new DeploymentOutcome(true, $"Published version {PublisherSocket.Text(answer, "version")} (code {answer["code"]})")
                    : new DeploymentOutcome(false, PublisherSocket.Text(answer, "error") ?? "the publisher gave no reason");
            }
        }
        return new DeploymentOutcome(false, "The publisher closed the connection before saying how it ended. Look at its log on the server before trying again: it may have published.");
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex FullCommit();
}
