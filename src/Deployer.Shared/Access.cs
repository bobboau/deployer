namespace Deployer.Shared;

public sealed record ScopeInfo(string Key, string Description);

/// <summary>What an access token may do. Every API endpoint requires exactly one of these.</summary>
public static class ApiScopes
{
    public const string All = "*";
    public const string ProjectsRead = "projects:read";
    public const string ProjectsWrite = "projects:write";
    public const string CredentialsRead = "credentials:read";
    public const string CredentialsWrite = "credentials:write";
    public const string HostingRead = "hosting:read";
    public const string HostingWrite = "hosting:write";
    public const string RunsRead = "runs:read";
    public const string RunsWrite = "runs:write";
    public const string TokensManage = "tokens:manage";

    public static readonly IReadOnlyList<ScopeInfo> Known =
    [
        new(ProjectsRead, "See projects, their environments, operations and deployment history."),
        new(ProjectsWrite, "Create, change and delete projects; test connections."),
        new(CredentialsRead, "See which credentials exist. Secrets are never readable."),
        new(CredentialsWrite, "Create, change and delete credentials."),
        new(HostingRead, "See the connections to hosting services."),
        new(HostingWrite, "Create, change and delete connections to hosting services; test them."),
        new(RunsRead, "See operation runs and their logs."),
        new(RunsWrite, "Start operations, answer their prompts and cancel them. This is what deploys."),
        new(TokensManage, "Create and revoke access tokens."),
        new(All, "Everything, including scopes added in the future."),
    ];

    public static bool Grants(IEnumerable<string> held, string needed) => held.Any(s => s == All || s == needed);
}

public sealed class ApiTokenDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    /// <summary>The first characters of the token, to tell tokens apart. Not enough to use it.</summary>
    public string Prefix { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

public sealed class CreateTokenRequest
{
    public string Name { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
    public int? ExpiresInDays { get; set; }
}

/// <summary>Returned once, when a token is created. The secret cannot be retrieved again.</summary>
public sealed class CreatedTokenDto
{
    public ApiTokenDto Token { get; set; } = new();
    public string Secret { get; set; } = "";
}

public sealed class WhoAmIDto
{
    public string Name { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
    /// <summary>True when access was granted for coming from the server's own machine, without a token.</summary>
    public bool IsLocal { get; set; }
    public IReadOnlyList<ScopeInfo> KnownScopes { get; set; } = [];
}

public sealed class DeploymentDto
{
    public Guid Id { get; set; }
    public Guid EnvironmentId { get; set; }
    public string EnvironmentName { get; set; } = "";
    public Guid? RunId { get; set; }
    public string ItemKind { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string ItemLabel { get; set; } = "";
    public string ArtifactName { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}
