namespace Deployer.Shared;

/// <param name="Label">A few words, for lists. <paramref name="Description"/> is the full sentence.</param>
public sealed record ScopeInfo(string Key, string Label, string Description);

/// <summary>
/// The permissions. A role is a set of them, a user holds those of their roles, and an access token can be
/// narrowed to some of its owner's. Every API endpoint requires exactly one.
/// </summary>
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
    public const string UsersManage = "users:manage";

    public static readonly IReadOnlyList<ScopeInfo> Known =
    [
        new(ProjectsRead, "See projects", "See projects, their environments, operations and deployment history."),
        new(ProjectsWrite, "Change projects", "Create, change and delete projects; test connections."),
        new(CredentialsRead, "See credentials", "See which credentials exist. Secrets are never readable."),
        new(CredentialsWrite, "Change credentials", "Create, change and delete credentials."),
        new(HostingRead, "See hosting connections", "See the connections to hosting services."),
        new(HostingWrite, "Change hosting connections", "Create, change and delete connections to hosting services; test them."),
        new(RunsRead, "See runs", "See operation runs and their logs."),
        new(RunsWrite, "Run operations (deploy)", "Start operations, answer their prompts and cancel them. This is what deploys."),
        new(TokensManage, "Own access tokens", "Create and revoke your own access tokens, for scripts and other programs."),
        new(UsersManage, "Manage users and roles", "Create, change and delete users and roles; see and revoke anyone's access tokens."),
        new(All, "Everything", "Everything, including permissions added in the future."),
    ];

    /// <summary>The permissions in words, for showing to people.</summary>
    public static string Describe(IReadOnlyCollection<string> scopes) =>
        scopes.Count == 0 ? "Nothing"
        : scopes.Contains(All) ? "Everything"
        : string.Join(", ", scopes.Select(s => Known.FirstOrDefault(k => k.Key == s)?.Label ?? s));

    public static bool Grants(IEnumerable<string> held, string needed) => held.Any(s => s == All || s == needed);

    /// <summary>What a token limited to <paramref name="token"/> may do when its owner holds <paramref name="owner"/>.</summary>
    public static List<string> Narrow(IReadOnlyCollection<string> owner, IReadOnlyCollection<string> token)
    {
        if (token.Contains(All)) return [.. owner];
        return [.. token.Where(s => Grants(owner, s))];
    }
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
    /// <summary>The user the token acts as. It can never do more than that user.</summary>
    public Guid? UserId { get; set; }
    public string UserName { get; set; } = "";
}

public sealed class CreateTokenRequest
{
    public string Name { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
    public int? ExpiresInDays { get; set; }
    /// <summary>The user the token will act as. Leave empty for yourself; another user needs users:manage.</summary>
    public Guid? UserId { get; set; }
}

/// <summary>What can be changed on an existing token. Its secret, user and expiry stay as they are.</summary>
public sealed class UpdateTokenRequest
{
    public string Name { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
}

/// <summary>Returned once, when a token is created. The secret cannot be retrieved again.</summary>
public sealed class CreatedTokenDto
{
    public ApiTokenDto Token { get; set; } = new();
    public string Secret { get; set; } = "";
}

public sealed class WhoAmIDto
{
    /// <summary>The user name.</summary>
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public Guid? UserId { get; set; }
    public List<string> Roles { get; set; } = [];
    public List<string> Scopes { get; set; } = [];
    /// <summary>True when signed in with a name and password, false when using an access token.</summary>
    public bool IsSession { get; set; }
    public IReadOnlyList<ScopeInfo> KnownScopes { get; set; } = [];
}

public sealed class UserDto
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsDisabled { get; set; }
    public List<Guid> RoleIds { get; set; } = [];
    /// <summary>Write-only. Required for a new user; on a change, empty keeps the current password.</summary>
    public string? Password { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastSignInAt { get; set; }
}

public sealed class RoleDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Scopes { get; set; } = [];
    /// <summary>Built-in roles cannot be changed or deleted.</summary>
    public bool IsBuiltIn { get; set; }
    public int UserCount { get; set; }
}

public sealed class SignInRequest
{
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
}

/// <summary>A signed-in session: an access token for this browser or program, acting as the user.</summary>
public sealed class SessionDto
{
    public string Token { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
}

public sealed class SetupStateDto
{
    /// <summary>True while there are no users: the first one is created without signing in.</summary>
    public bool SetupRequired { get; set; }
}

public sealed class ChangePasswordRequest
{
    public string CurrentPassword { get; set; } = "";
    public string NewPassword { get; set; } = "";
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
    /// <summary>True when this only stood in for the item (a maintenance page); the item does not count as deployed by it.</summary>
    public bool StandIn { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}
