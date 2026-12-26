using System.Net;
using System.Text.Json;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Providers.Forgejo;

/// <summary>
/// A repository on a Forgejo server (Gitea servers answer the same way) as a source: releases with their
/// attached files, Actions runs as builds, tags and merged pull requests. Whatever has no file of its own
/// (a tag, a build, a merged pull request, a release without attachments) offers the code of its commit as
/// a .tar.gz, which is what gets deployed for projects that are installed from their source.
/// </summary>
public sealed class ForgejoSourceProvider(IHttpClientFactory http) : ISourceProvider
{
    private const string Server = "server", Owner = "owner", Repository = "repository", Workflow = "workflow";
    private const string ReleaseAsset = "release-asset", SourceArchive = "source-archive";
    /// <summary>The most a server hands out per request unless its administrator raised it.</summary>
    private const int Page = 50;

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = "forgejo",
        DisplayName = "Forgejo",
        Description = "Releases, Actions builds, tags and merged pull requests of a repository on a Forgejo or Gitea server.",
        AllowsAnonymous = true,
        CredentialTypeKeys = [ForgejoTokenCredential.Key],
        Fields =
        [
            new()
            {
                Key = Server, Label = "Server address", Required = true, Placeholder = "https://git.example.com",
                Help = "The address the server's pages open at, including its folder if it has one (https://example.com/git).",
            },
            new()
            {
                Key = Owner, Label = "Owner", Required = true, Lookup = true, DependsOn = [Server],
                Help = "The user or organization that owns the repository. With a credential, yours are listed.",
            },
            new() { Key = Repository, Label = "Repository", Required = true, Lookup = true, DependsOn = [Server, Owner] },
            new()
            {
                Key = Workflow, Label = "Build workflow", Placeholder = "build.yml",
                Help = "The workflow file whose runs count as builds. Leave blank to use the runs of every workflow.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) =>
        $"{config.GetValueOrDefault(Owner)}/{config.GetValueOrDefault(Repository)}";

    public async Task<IReadOnlyList<SourceItem>> ListReleasesAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        using var releases = await GetJsonAsync(context, $"releases?limit={PageSize(query.Limit)}", ct);
        var commits = await TagCommitsAsync(context, ct);
        var repository = context.Require(Repository);

        var items = new List<SourceItem>();
        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (Bool(release, "draft")) continue;
            var prerelease = Bool(release, "prerelease");
            if (prerelease && !query.IncludePrereleases) continue;

            var id = release.GetProperty("id").GetInt64();
            var tag = Text(release, "tag_name") ?? "";
            var name = Text(release, "name");
            var commit = commits.GetValueOrDefault(tag);
            if (query.CommitSha is not null && !SameCommit(commit, query.CommitSha)) continue;

            var files = release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array
                ? assets.EnumerateArray().Select(a => new SourceArtifact(
                    $"{id}/{a.GetProperty("id").GetInt64()}", Text(a, "name") ?? "", ReleaseAsset, Number(a, "size"))).ToList()
                : [];
            if (files.Count == 0 && tag.Length > 0) files.Add(Archive(repository, tag, tag));

            items.Add(new SourceItem
            {
                Kind = SourceItemKinds.Release,
                Id = id.ToString(),
                Label = string.IsNullOrWhiteSpace(name) || name == tag ? tag : $"{name} ({tag})",
                Version = tag,
                CommitSha = commit,
                Status = prerelease ? "pre-release" : "release",
                CreatedAt = Date(release, "published_at") ?? Date(release, "created_at"),
                Url = Text(release, "html_url"),
                Artifacts = files,
                Properties = Properties(("author", Text(release, "author", "login")), ("target", Text(release, "target_commitish"))),
            });
        }
        return [.. items.Take(query.Limit)];
    }

    public async Task<IReadOnlyList<SourceItem>> ListBuildsAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        // The server filters little itself, so read the newest runs and narrow them here.
        using var runs = await GetJsonAsync(context, $"actions/runs?limit={Page}", ct);
        var workflow = context.Get(Workflow);
        var repository = context.Require(Repository);
        if (!runs.RootElement.TryGetProperty("workflow_runs", out var list) || list.ValueKind != JsonValueKind.Array) return [];

        return [.. list.EnumerateArray()
            .Where(run => workflow is null || string.Equals(Text(run, "workflow_id"), workflow, StringComparison.OrdinalIgnoreCase))
            .Where(run => query.Branch is null || Text(run, "prettyref") == query.Branch)
            .Where(run => query.CommitSha is null || SameCommit(Text(run, "commit_sha"), query.CommitSha))
            .Where(run => !query.OnlySuccessful || Text(run, "status") == "success")
            .Take(query.Limit)
            .Select(run =>
            {
                var number = Number(run, "index_in_repo") ?? Number(run, "id") ?? 0;
                var commit = Text(run, "commit_sha");
                return new SourceItem
                {
                    Kind = SourceItemKinds.Build,
                    Id = (Number(run, "id") ?? number).ToString(),
                    Label = $"{Text(run, "workflow_id")} #{number}: {Text(run, "title")}",
                    Version = number.ToString(),
                    CommitSha = commit,
                    Branch = Text(run, "prettyref"),
                    Status = Text(run, "status"),
                    CreatedAt = Date(run, "created"),
                    Url = Text(run, "html_url"),
                    Artifacts = commit is null ? [] : [Archive(repository, commit, Short(commit))],
                    Properties = Properties(("workflow", Text(run, "workflow_id")), ("event", Text(run, "event")),
                        ("actor", Text(run, "trigger_user", "login"))),
                };
            })];
    }

    public async Task<IReadOnlyList<SourceItem>> ListTagsAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        using var tags = await GetJsonAsync(context, $"tags?limit={PageSize(query.Limit)}", ct);
        var repository = context.Require(Repository);
        return [.. tags.RootElement.EnumerateArray().Take(query.Limit).Select(tag =>
        {
            var name = Text(tag, "name") ?? "";
            return new SourceItem
            {
                Kind = SourceItemKinds.Tag, Id = name, Label = name, Version = name, CommitSha = Text(tag, "commit", "sha"),
                CreatedAt = Date(tag, "commit", "created"),
                Artifacts = [Archive(repository, name, name)],
            };
        })];
    }

    public async Task<IReadOnlyList<SourceItem>> ListMergesAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        var repository = context.Require(Repository);
        var merged = new List<JsonElement>();
        var documents = new List<JsonDocument>();
        try
        {
            // Closed pull requests include the ones closed without merging, so read on until there are enough.
            for (var page = 1; page <= 6 && merged.Count < query.Limit; page++)
            {
                var pulls = await GetJsonAsync(context, $"pulls?state=closed&sort=recentupdate&limit={Page}&page={page}", ct);
                documents.Add(pulls);
                var all = pulls.RootElement.EnumerateArray().ToList();
                merged.AddRange(all
                    .Where(pull => Bool(pull, "merged") && Text(pull, "merge_commit_sha") is not null)
                    .Where(pull => query.Branch is null || Text(pull, "base", "ref") == query.Branch));
                if (all.Count < Page) break;
            }

            return [.. merged
                .OrderByDescending(pull => DateOf(pull, "merged_at"))
                .Take(query.Limit)
                .Select(pull =>
                {
                    var number = Number(pull, "number") ?? 0;
                    var commit = Text(pull, "merge_commit_sha")!;
                    return new SourceItem
                    {
                        Kind = SourceItemKinds.Merge,
                        Id = number.ToString(),
                        Label = $"#{number}: {Text(pull, "title")}",
                        Version = $"#{number}",
                        CommitSha = commit,
                        Branch = Text(pull, "base", "ref"),
                        Status = "merged",
                        CreatedAt = DateOf(pull, "merged_at"),
                        Url = Text(pull, "html_url"),
                        Artifacts = [Archive(repository, commit, Short(commit))],
                        Properties = Properties(("author", Text(pull, "user", "login")), ("from", Text(pull, "head", "ref")),
                            ("mergedBy", Text(pull, "merged_by", "login"))),
                    };
                })];
        }
        finally
        {
            foreach (var document in documents) document.Dispose();
        }
    }

    public async Task<Stream> OpenArtifactAsync(ProviderContext context, SourceArtifact artifact, CancellationToken ct)
    {
        Uri address;
        switch (artifact.Kind)
        {
            case SourceArchive:
                address = new Uri($"{RepositoryRoot(context)}/archive/{Uri.EscapeDataString(artifact.Id)}.tar.gz");
                break;
            case ReleaseAsset when artifact.Id.Split('/') is [var release, var asset]:
            {
                using var details = await GetJsonAsync(context, $"releases/{Uri.EscapeDataString(release)}/assets/{Uri.EscapeDataString(asset)}", ct);
                var link = Text(details.RootElement, "browser_download_url")
                           ?? throw new ProviderException($"The server gave no download address for '{artifact.Name}'.");
                address = new Uri(link);
                // The server reports the address it believes it has; the token is only ever sent to the configured one.
                var configured = new Uri(ServerRoot(context));
                if (!string.Equals(address.Host, configured.Host, StringComparison.OrdinalIgnoreCase) || address.Port != configured.Port)
                    address = new UriBuilder(address) { Scheme = configured.Scheme, Host = configured.Host, Port = configured.Port }.Uri;
                break;
            }
            default:
                throw new ProviderException($"'{artifact.Name}' is not an artifact this provider can download.");
        }

        var request = new HttpRequestMessage(HttpMethod.Get, address);
        Authorize(request, context);
        var response = await http.CreateClient(ForgejoModule.HttpClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadAsStreamAsync(ct);
    }

    public async Task<ProviderTestResult> TestAsync(ProviderContext context, CancellationToken ct)
    {
        using var repository = await GetJsonAsync(context, "", ct);
        var visibility = Bool(repository.RootElement, "private") ? "private" : "public";
        var how = context.Credential is null ? "anonymously" : "with the credential";
        return new ProviderTestResult(true, $"Connected {how} to {Text(repository.RootElement, "full_name")} ({visibility}).");
    }

    public async Task<IReadOnlyList<FieldOption>> ListBranchesAsync(ProviderContext context, CancellationToken ct)
    {
        using var branches = await GetJsonAsync(context, $"branches?limit={Page}", ct);
        return [.. branches.RootElement.EnumerateArray().Select(b => Text(b, "name")).OfType<string>()
            .Select(name => new FieldOption(name, name))];
    }

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext context, string fieldKey, CancellationToken ct)
    {
        switch (fieldKey)
        {
            case Owner:
            {
                if (context.Credential is null)
                    throw new ProviderException("Owners can only be listed with a credential.");
                using var user = await GetRootJsonAsync(context, "user", ct);
                using var organizations = await GetRootJsonAsync(context, $"user/orgs?limit={Page}", ct);
                var options = new List<FieldOption>();
                if (Text(user.RootElement, "login") is { } login)
                {
                    var fullName = Text(user.RootElement, "full_name");
                    options.Add(new FieldOption(login, string.IsNullOrWhiteSpace(fullName) ? login : fullName, $"{login} · your account"));
                }
                // Repositories shared with the account belong to other owners; list those owners too.
                using var mine = await GetRootJsonAsync(context, $"user/repos?limit={Page}", ct);
                var known = options.Select(o => o.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var organization in organizations.RootElement.EnumerateArray())
                {
                    if (Text(organization, "username") is not { } name || !known.Add(name)) continue;
                    var fullName = Text(organization, "full_name");
                    options.Add(new FieldOption(name, string.IsNullOrWhiteSpace(fullName) ? name : fullName, $"{name} · organization"));
                }
                foreach (var repository in mine.RootElement.EnumerateArray())
                {
                    if (Text(repository, "owner", "login") is { } other && known.Add(other))
                        options.Add(new FieldOption(other, other, "shares a repository with you"));
                }
                return options;
            }
            case Repository:
            {
                var owner = context.Require(Owner);
                var found = new Dictionary<string, FieldOption>(StringComparer.OrdinalIgnoreCase);
                if (context.Credential is not null)
                {
                    // Includes private repositories the credential can reach.
                    using var mine = await GetRootJsonAsync(context, $"user/repos?limit={Page}", ct);
                    foreach (var repository in mine.RootElement.EnumerateArray()
                                 .Where(r => string.Equals(Text(r, "owner", "login"), owner, StringComparison.OrdinalIgnoreCase)))
                        Add(repository);
                }
                try
                {
                    using var theirs = await GetRootJsonAsync(context, $"users/{Uri.EscapeDataString(owner)}/repos?limit={Page}", ct);
                    foreach (var repository in theirs.RootElement.EnumerateArray()) Add(repository);
                }
                catch (ProviderException) when (found.Count > 0)
                {
                    // What the credential can see is already listed; the public list is only an addition.
                }
                return [.. found.Values];

                void Add(JsonElement repository)
                {
                    if (Text(repository, "name") is not { } name) return;
                    var details = new[] { Bool(repository, "private") ? "private" : "public", Text(repository, "description") };
                    found.TryAdd(name, new FieldOption(name, name, string.Join(" · ", details.Where(d => !string.IsNullOrWhiteSpace(d)))));
                }
            }
            default:
                return [];
        }
    }

    /// <summary>Tag name to commit, from one request. Releases only carry a tag name, not the commit it points at.</summary>
    private async Task<Dictionary<string, string>> TagCommitsAsync(ProviderContext context, CancellationToken ct)
    {
        using var tags = await GetJsonAsync(context, $"tags?limit={Page}", ct);
        var result = new Dictionary<string, string>();
        foreach (var tag in tags.RootElement.EnumerateArray())
        {
            if (Text(tag, "name") is { } name && Text(tag, "commit", "sha") is { } sha) result[name] = sha;
        }
        return result;
    }

    private static SourceArtifact Archive(string repository, string reference, string shortName) =>
        new(reference, $"{repository}-{shortName.Replace('/', '-')}.tar.gz", SourceArchive);

    private Task<JsonDocument> GetJsonAsync(ProviderContext context, string path, CancellationToken ct) =>
        SendAsync(context, path.Length == 0 ? ApiRepository(context) : $"{ApiRepository(context)}/{path}", ct);

    private Task<JsonDocument> GetRootJsonAsync(ProviderContext context, string path, CancellationToken ct) =>
        SendAsync(context, $"{ServerRoot(context)}/api/v1/{path}", ct);

    private async Task<JsonDocument> SendAsync(ProviderContext context, string address, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.ParseAdd("application/json");
        Authorize(request, context);
        HttpResponseMessage response;
        try
        {
            response = await http.CreateClient(ForgejoModule.HttpClientName).SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"The server at {ServerRoot(context)} could not be reached: {ex.Message}", ex);
        }
        using (response)
        {
            await EnsureSuccessAsync(response, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            try
            {
                return JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new ProviderException("The server did not answer the way a Forgejo server does. Check the server address: it must be where the server's pages open, including its folder.", ex);
            }
        }
    }

    private static string ServerRoot(ProviderContext context)
    {
        var server = context.Require(Server).TrimEnd('/');
        if (!Uri.TryCreate(server, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            throw new ProviderException("The server address must start with http:// or https://.");
        return server;
    }

    private static string RepositoryPath(ProviderContext context) =>
        $"{Uri.EscapeDataString(context.Require(Owner))}/{Uri.EscapeDataString(context.Require(Repository))}";

    private static string ApiRepository(ProviderContext context) => $"{ServerRoot(context)}/api/v1/repos/{RepositoryPath(context)}";

    /// <summary>The repository's own pages, where archives of any commit are served.</summary>
    private static string RepositoryRoot(ProviderContext context) => ApiRepository(context);

    private static void Authorize(HttpRequestMessage request, ProviderContext context)
    {
        if (context.Credential is not { } credential) return;
        if (credential.TypeKey != ForgejoTokenCredential.Key)
            throw new ProviderException("The selected credential is not a Forgejo access token.");
        var token = credential.Get(ForgejoTokenCredential.Token) ?? throw new ProviderException("The Forgejo credential has no token.");
        request.Headers.TryAddWithoutValidation("Authorization", $"token {token.Trim()}");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        var detail = "";
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            detail = Text(body.RootElement, "message") ?? "";
        }
        catch (JsonException) { }

        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "The server rejected the token. It may be wrong, expired or deleted.",
            HttpStatusCode.Forbidden when response.RequestMessage?.Headers.Contains("Authorization") != true =>
                $"The server refused the request without a credential: choose one. {detail}",
            HttpStatusCode.Forbidden => $"The server refused the request: the token lacks permission for it. {detail}",
            HttpStatusCode.NotFound => "The server found nothing at that address. Check the server address, owner and repository; a private repository also looks like this without a credential that can read it.",
            _ => $"The server answered {(int)response.StatusCode}. {detail}",
        };
        response.Dispose();
        throw new ProviderException(message.Trim());
    }

    private static int PageSize(int limit) => Math.Clamp(limit, 1, Page);

    private static string Short(string commit) => commit[..Math.Min(7, commit.Length)];

    private static bool SameCommit(string? a, string b) =>
        a is not null && (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase));

    private static string? Text(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element)) return null;
        }
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private static long? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64() : null;

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTime? Date(JsonElement element, params string[] path) =>
        Text(element, path) is { } text && DateTimeOffset.TryParse(text, out var value) ? value.UtcDateTime : null;

    private static DateTime? DateOf(JsonElement element, string name) => Date(element, name);

    private static Dictionary<string, string> Properties(params (string Key, string? Value)[] values) =>
        values.Where(v => !string.IsNullOrEmpty(v.Value)).ToDictionary(v => v.Key, v => v.Value!);
}
