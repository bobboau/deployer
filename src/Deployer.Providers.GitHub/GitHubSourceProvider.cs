using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Providers.GitHub;

/// <summary>
/// GitHub as a source: releases (with their assets), GitHub Actions workflow runs as builds (with their
/// artifacts) and tags. Works anonymously against public repositories, within GitHub's anonymous rate
/// limit, except for downloading build artifacts, which GitHub only allows with a token.
/// </summary>
public sealed class GitHubSourceProvider(IHttpClientFactory http) : ISourceProvider
{
    private const string Owner = "owner", Repository = "repository", Workflow = "workflow", ApiUrl = "apiUrl";
    private const string DefaultApiUrl = "https://api.github.com";
    private const string ActionsArtifact = "actions-artifact", ReleaseAsset = "release-asset", SourceArchive = "source-archive";

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = "github",
        DisplayName = "GitHub",
        Description = "Releases, GitHub Actions builds and tags of a GitHub repository.",
        AllowsAnonymous = true,
        CredentialTypeKeys = [GitHubTokenCredential.Key],
        Fields =
        [
            new()
            {
                Key = Owner, Label = "Owner", Required = true, Lookup = true, Placeholder = "octocat",
                Help = "The user or organization that owns the repository. With a credential, yours are listed.",
            },
            new() { Key = Repository, Label = "Repository", Required = true, Lookup = true, DependsOn = [Owner], Placeholder = "hello-world" },
            new()
            {
                Key = Workflow, Label = "Build workflow", Lookup = true, DependsOn = [Owner, Repository], Placeholder = "build.yml",
                Help = "The workflow file whose runs count as builds. Leave blank to use the runs of every workflow.",
            },
            new()
            {
                Key = ApiUrl, Label = "API URL", Placeholder = DefaultApiUrl,
                Help = "Only for GitHub Enterprise Server, e.g. https://github.example.com/api/v3.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) =>
        $"{config.GetValueOrDefault(Owner)}/{config.GetValueOrDefault(Repository)}";

    public async Task<IReadOnlyList<SourceItem>> ListReleasesAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        using var releases = await GetJsonAsync(context, $"releases?per_page={PageSize(query.Limit)}", ct);
        var commits = await TagCommitsAsync(context, ct);

        var items = new List<SourceItem>();
        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (Bool(release, "draft")) continue;
            var prerelease = Bool(release, "prerelease");
            if (prerelease && !query.IncludePrereleases) continue;

            var tag = Text(release, "tag_name") ?? "";
            var name = Text(release, "name");
            var commit = commits.GetValueOrDefault(tag);
            if (query.CommitSha is not null && !SameCommit(commit, query.CommitSha)) continue;

            items.Add(new SourceItem
            {
                Kind = SourceItemKinds.Release,
                Id = release.GetProperty("id").GetInt64().ToString(),
                Label = string.IsNullOrWhiteSpace(name) || name == tag ? tag : $"{name} ({tag})",
                Version = tag,
                CommitSha = commit,
                Status = prerelease ? "pre-release" : "release",
                CreatedAt = Date(release, "published_at") ?? Date(release, "created_at"),
                Url = Text(release, "html_url"),
                Artifacts = [.. release.GetProperty("assets").EnumerateArray().Select(a => new SourceArtifact(
                    a.GetProperty("id").GetInt64().ToString(), Text(a, "name") ?? "", ReleaseAsset, a.GetProperty("size").GetInt64()))],
                Properties = Properties(("author", Text(release, "author", "login")), ("target", Text(release, "target_commitish"))),
            });
        }
        return [.. items.Take(query.Limit)];
    }

    public async Task<IReadOnlyList<SourceItem>> ListBuildsAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        var path = context.Get(Workflow) is { } workflow
            ? $"actions/workflows/{Uri.EscapeDataString(workflow)}/runs"
            : "actions/runs";
        var url = $"{path}?per_page={PageSize(query.Limit)}";
        if (query.Branch is not null) url += $"&branch={Uri.EscapeDataString(query.Branch)}";
        if (query.CommitSha is not null) url += $"&head_sha={Uri.EscapeDataString(query.CommitSha)}";
        if (query.OnlySuccessful) url += "&status=success";

        using var runs = await GetJsonAsync(context, url, ct);
        var runList = runs.RootElement.GetProperty("workflow_runs").EnumerateArray().Take(query.Limit).ToList();
        var artifacts = await ArtifactsByRunAsync(context, [.. runList.Select(r => r.GetProperty("id").GetInt64())], ct);

        return [.. runList.Select(run =>
        {
            var id = run.GetProperty("id").GetInt64();
            var number = run.GetProperty("run_number").GetInt32();
            return new SourceItem
            {
                Kind = SourceItemKinds.Build,
                Id = id.ToString(),
                Label = $"{Text(run, "name")} #{number}: {Text(run, "display_title")}",
                Version = number.ToString(),
                CommitSha = Text(run, "head_sha"),
                Branch = Text(run, "head_branch"),
                Status = Text(run, "conclusion") ?? Text(run, "status"),
                CreatedAt = Date(run, "created_at"),
                Url = Text(run, "html_url"),
                Artifacts = artifacts.GetValueOrDefault(id) ?? [],
                Properties = Properties(("workflow", Text(run, "name")), ("event", Text(run, "event")), ("actor", Text(run, "actor", "login"))),
            };
        })];
    }

    public async Task<IReadOnlyList<SourceItem>> ListTagsAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        using var tags = await GetJsonAsync(context, $"tags?per_page={PageSize(query.Limit)}", ct);
        return [.. tags.RootElement.EnumerateArray().Take(query.Limit).Select(tag =>
        {
            var name = Text(tag, "name") ?? "";
            return new SourceItem
            {
                Kind = SourceItemKinds.Tag, Id = name, Label = name, Version = name, CommitSha = Text(tag, "commit", "sha"),
            };
        })];
    }

    public async Task<IReadOnlyList<SourceItem>> ListMergesAsync(ProviderContext context, SourceQuery query, CancellationToken ct)
    {
        // Closed pull requests include the ones closed without merging, so read more than asked for.
        var url = "pulls?state=closed&sort=updated&direction=desc&per_page=100";
        if (query.Branch is not null) url += $"&base={Uri.EscapeDataString(query.Branch)}";
        using var pulls = await GetJsonAsync(context, url, ct);
        var repository = context.Require(Repository);

        return [.. pulls.RootElement.EnumerateArray()
            .Where(pull => Date(pull, "merged_at") is not null && Text(pull, "merge_commit_sha") is not null)
            .OrderByDescending(pull => Date(pull, "merged_at"))
            .Take(query.Limit)
            .Select(pull =>
            {
                var number = pull.GetProperty("number").GetInt32();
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
                    CreatedAt = Date(pull, "merged_at"),
                    Url = Text(pull, "html_url"),
                    Artifacts = [new SourceArtifact(commit, $"{repository}-{commit[..Math.Min(7, commit.Length)]}.tar.gz", SourceArchive)],
                    Properties = Properties(("author", Text(pull, "user", "login")), ("from", Text(pull, "head", "ref"))),
                };
            })];
    }

    public async Task<Stream> OpenArtifactAsync(ProviderContext context, SourceArtifact artifact, CancellationToken ct)
    {
        HttpRequestMessage request;
        switch (artifact.Kind)
        {
            case ActionsArtifact:
                if (context.Credential is null)
                    throw new ProviderException("GitHub only allows build artifacts to be downloaded with a token, even from public repositories. Give the project's source a credential.");
                request = Request(context, $"actions/artifacts/{artifact.Id}/zip");
                break;
            case ReleaseAsset:
                request = Request(context, $"releases/assets/{artifact.Id}", accept: "application/octet-stream");
                break;
            case SourceArchive:
                request = Request(context, $"tarball/{Uri.EscapeDataString(artifact.Id)}");
                break;
            default:
                throw new ProviderException($"'{artifact.Name}' is not an artifact this provider can download.");
        }

        // Both endpoints redirect to storage; HttpClient follows and drops the Authorization header as it should.
        var response = await http.CreateClient(GitHubModule.HttpClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadAsStreamAsync(ct);
    }

    public async Task<ProviderTestResult> TestAsync(ProviderContext context, CancellationToken ct)
    {
        using var response = await http.CreateClient(GitHubModule.HttpClientName).SendAsync(Request(context, ""), ct);
        await EnsureSuccessAsync(response, ct);
        using var repository = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var visibility = Bool(repository.RootElement, "private") ? "private" : "public";
        var remaining = response.Headers.TryGetValues("x-ratelimit-remaining", out var values) ? values.FirstOrDefault() : null;
        var how = context.Credential is null ? "anonymously" : "with the credential";
        return new ProviderTestResult(true,
            $"Connected {how} to {Text(repository.RootElement, "full_name")} ({visibility})." +
            (remaining is null ? "" : $" {remaining} API requests left this hour."));
    }

    public async Task<IReadOnlyList<FieldOption>> ListBranchesAsync(ProviderContext context, CancellationToken ct)
    {
        using var branches = await GetJsonAsync(context, "branches?per_page=100", ct);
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
                using var organizations = await GetRootJsonAsync(context, "user/orgs?per_page=100", ct);
                var options = new List<FieldOption>();
                if (Text(user.RootElement, "login") is { } login)
                    options.Add(new FieldOption(login, Text(user.RootElement, "name") ?? login, $"{login} · your account"));
                options.AddRange(organizations.RootElement.EnumerateArray().Select(o => Text(o, "login")).OfType<string>()
                    .Select(o => new FieldOption(o, o, "organization")));
                return options;
            }
            case Repository:
            {
                var owner = context.Require(Owner);
                var found = new Dictionary<string, FieldOption>(StringComparer.OrdinalIgnoreCase);
                if (context.Credential is not null)
                {
                    // Includes private repositories the credential can reach.
                    using var mine = await GetRootJsonAsync(context, "user/repos?per_page=100&sort=pushed", ct);
                    foreach (var repository in mine.RootElement.EnumerateArray()
                                 .Where(r => string.Equals(Text(r, "owner", "login"), owner, StringComparison.OrdinalIgnoreCase)))
                        Add(repository);
                }
                using var theirs = await GetRootJsonAsync(context, $"users/{Uri.EscapeDataString(owner)}/repos?per_page=100&sort=pushed", ct);
                foreach (var repository in theirs.RootElement.EnumerateArray()) Add(repository);
                return [.. found.Values];

                void Add(JsonElement repository)
                {
                    if (Text(repository, "name") is not { } name) return;
                    var details = new[] { Bool(repository, "private") ? "private" : "public", Text(repository, "description") };
                    found.TryAdd(name, new FieldOption(name, name, string.Join(" · ", details.Where(d => !string.IsNullOrWhiteSpace(d)))));
                }
            }
            case Workflow:
            {
                using var workflows = await GetJsonAsync(context, "actions/workflows?per_page=100", ct);
                return [.. workflows.RootElement.GetProperty("workflows").EnumerateArray()
                    .Where(w => Text(w, "path") is { Length: > 0 })
                    .Select(w =>
                    {
                        var path = Text(w, "path")!;
                        var file = path[(path.LastIndexOf('/') + 1)..];
                        return new FieldOption(file, Text(w, "name") ?? file, path);
                    })];
            }
            default:
                return [];
        }
    }

    private async Task<JsonDocument> GetRootJsonAsync(ProviderContext context, string path, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiRoot(context)}/{path}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        Authorize(request, context);
        using var response = await http.CreateClient(GitHubModule.HttpClientName).SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Tag name to commit, from one request. Releases only carry a tag name, not the commit it points at.</summary>
    private async Task<Dictionary<string, string>> TagCommitsAsync(ProviderContext context, CancellationToken ct)
    {
        using var tags = await GetJsonAsync(context, "tags?per_page=100", ct);
        var result = new Dictionary<string, string>();
        foreach (var tag in tags.RootElement.EnumerateArray())
        {
            if (Text(tag, "name") is { } name && Text(tag, "commit", "sha") is { } sha) result[name] = sha;
        }
        return result;
    }

    private async Task<Dictionary<long, List<SourceArtifact>>> ArtifactsByRunAsync(ProviderContext context, List<long> runIds, CancellationToken ct)
    {
        var result = new Dictionary<long, List<SourceArtifact>>();
        if (runIds.Count == 0) return result;

        // One request covers every run when the repository holds few artifacts, which keeps anonymous
        // use within the rate limit. Otherwise ask per run.
        using var recent = await GetJsonAsync(context, "actions/artifacts?per_page=100", ct);
        if (recent.RootElement.GetProperty("total_count").GetInt32() <= 100)
        {
            Collect(recent.RootElement);
            return result;
        }

        foreach (var runId in runIds)
        {
            using var page = await GetJsonAsync(context, $"actions/runs/{runId}/artifacts?per_page=100", ct);
            Collect(page.RootElement);
        }
        return result;

        void Collect(JsonElement root)
        {
            foreach (var artifact in root.GetProperty("artifacts").EnumerateArray())
            {
                if (Bool(artifact, "expired")) continue;
                if (!artifact.TryGetProperty("workflow_run", out var run) || run.ValueKind != JsonValueKind.Object) continue;
                var runId = run.GetProperty("id").GetInt64();
                if (!result.TryGetValue(runId, out var list)) result[runId] = list = [];
                list.Add(new SourceArtifact(
                    artifact.GetProperty("id").GetInt64().ToString(), Text(artifact, "name") ?? "", ActionsArtifact,
                    artifact.GetProperty("size_in_bytes").GetInt64()));
            }
        }
    }

    private async Task<JsonDocument> GetJsonAsync(ProviderContext context, string path, CancellationToken ct)
    {
        using var response = await http.CreateClient(GitHubModule.HttpClientName).SendAsync(Request(context, path), ct);
        await EnsureSuccessAsync(response, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private static HttpRequestMessage Request(ProviderContext context, string path, string accept = "application/vnd.github+json")
    {
        var repository = $"{ApiRoot(context)}/repos/{Uri.EscapeDataString(context.Require(Owner))}/{Uri.EscapeDataString(context.Require(Repository))}";
        var request = new HttpRequestMessage(HttpMethod.Get, path.Length == 0 ? repository : $"{repository}/{path}");
        request.Headers.Accept.ParseAdd(accept);
        Authorize(request, context);
        return request;
    }

    private static string ApiRoot(ProviderContext context) => (context.Get(ApiUrl) ?? DefaultApiUrl).TrimEnd('/');

    private static void Authorize(HttpRequestMessage request, ProviderContext context)
    {
        if (context.Credential is not { } credential) return;
        if (credential.TypeKey != GitHubTokenCredential.Key)
            throw new ProviderException("The selected credential is not a GitHub credential.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            credential.Get(GitHubTokenCredential.Token) ?? throw new ProviderException("The GitHub credential has no token."));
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

        var rateLimited = response.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.FirstOrDefault() == "0";
        var message = response.StatusCode switch
        {
            _ when rateLimited => "GitHub's API rate limit is used up. Anonymous access allows only 60 requests an hour; add a credential to raise it.",
            HttpStatusCode.Unauthorized => "GitHub rejected the token. It may be wrong, expired or revoked.",
            HttpStatusCode.Forbidden => $"GitHub refused the request: the token lacks permission for it. {detail}",
            HttpStatusCode.NotFound => "GitHub found nothing at that address. Check the owner, repository and workflow names; a private repository also looks like this without a credential that can read it.",
            _ => $"GitHub answered {(int)response.StatusCode}. {detail}",
        };
        response.Dispose();
        throw new ProviderException(message.Trim());
    }

    private static int PageSize(int limit) => Math.Clamp(limit, 1, 100);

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

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTime? Date(JsonElement element, string name) =>
        Text(element, name) is { } text && DateTimeOffset.TryParse(text, out var value) ? value.UtcDateTime : null;

    private static Dictionary<string, string> Properties(params (string Key, string? Value)[] values) =>
        values.Where(v => !string.IsNullOrEmpty(v.Value)).ToDictionary(v => v.Key, v => v.Value!);
}
