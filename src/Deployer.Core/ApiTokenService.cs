using System.Security.Cryptography;
using System.Text;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>Who a valid token acts as, and what it may do right now.</summary>
public sealed record TokenIdentity(
    Guid TokenId, Guid UserId, string UserName, string DisplayName, List<string> Roles, List<string> Scopes, bool IsSession);

/// <summary>
/// Access tokens for the API. A token is a random secret shown once at creation; only its SHA-256 is kept,
/// so a copy of the database does not yield usable tokens. Every token acts as a user and can do at most
/// what that user can do at the moment of the call: its own scopes only narrow that further. Signing in
/// with a password creates a token too (a session), so there is one way into the API, not two.
/// </summary>
public sealed class ApiTokenService(DeployerDbContext db)
{
    public const string SecretPrefix = "dpl_";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <param name="ownerUserId">Whose tokens; null for everybody's.</param>
    public async Task<List<ApiTokenDto>> ListAsync(Guid? ownerUserId, CancellationToken ct)
    {
        var tokens = await db.ApiTokens.AsNoTracking()
            .Where(t => !t.IsSession && t.UserId != null && (ownerUserId == null || t.UserId == ownerUserId))
            .OrderByDescending(t => t.CreatedAt).ToListAsync(ct);
        var names = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.UserName, ct);
        return [.. tokens.Select(t => ToDto(t, names.GetValueOrDefault(t.UserId!.Value, "")))];
    }

    /// <param name="callerUserId">The user asking; null on the server's own command line.</param>
    /// <param name="callerScopes">What the caller may do. A token can never be given more than its creator has.</param>
    public async Task<CreatedTokenDto> CreateAsync(CreateTokenRequest request, Guid? callerUserId, IReadOnlyCollection<string> callerScopes, CancellationToken ct)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Name)) errors.Add("Name is required.");
        if (request.ExpiresInDays is <= 0) errors.Add("Expiry must be at least one day.");

        var ownerId = request.UserId ?? callerUserId;
        User? owner = null;
        if (ownerId is null) errors.Add("Choose the user this token will act as.");
        else if (ownerId != callerUserId && !ApiScopes.Grants(callerScopes, ApiScopes.UsersManage))
            errors.Add("Creating a token for another user needs the permission to manage users.");
        else if ((owner = await db.Users.AsNoTracking().WithRoles().FirstOrDefaultAsync(u => u.Id == ownerId, ct)) is null)
            errors.Add("The user for this token does not exist.");
        var scopes = CheckScopes(request.Scopes, [], callerScopes, errors);
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        var (token, secret) = New(owner!.Id, request.Name.Trim(), string.Join(' ', scopes),
            request.ExpiresInDays is { } days ? DateTime.UtcNow.AddDays(days) : null, isSession: false);
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        return new CreatedTokenDto { Token = ToDto(token, owner.UserName), Secret = secret };
    }

    /// <summary>
    /// Renames a token or changes what it is limited to. The secret stays the same, so whatever uses the
    /// token keeps working, with the new limits from its next call on.
    /// </summary>
    /// <param name="onlyIfOwnedBy">When set, a token of any other user is treated as not existing.</param>
    public async Task<ApiTokenDto> UpdateAsync(Guid id, UpdateTokenRequest request, Guid? onlyIfOwnedBy, IReadOnlyCollection<string> callerScopes, CancellationToken ct)
    {
        var token = await db.ApiTokens.FirstOrDefaultAsync(
                        t => t.Id == id && !t.IsSession && t.UserId != null && (onlyIfOwnedBy == null || t.UserId == onlyIfOwnedBy), ct)
                    ?? throw new NotFoundException("Token");
        var owner = await db.Users.AsNoTracking().WithRoles().FirstOrDefaultAsync(u => u.Id == token.UserId, ct);
        var errors = new List<string>();
        if (token.RevokedAt is not null) errors.Add("A revoked token cannot be changed.");
        if (string.IsNullOrWhiteSpace(request.Name)) errors.Add("Name is required.");
        var scopes = CheckScopes(request.Scopes, AccessRules.Split(token.Scopes), callerScopes, errors);
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        token.Name = request.Name.Trim();
        token.Scopes = string.Join(' ', scopes);
        await db.SaveChangesAsync(ct);
        return ToDto(token, owner?.UserName ?? "");
    }

    /// <summary>
    /// The scopes asked for, cleaned up, with an error for each one the caller may not hand out. A caller
    /// can add only what they hold themselves; "everything the user can do" only when they may do everything,
    /// since such a token follows its user's roles from then on. What the token already has may always stay.
    /// </summary>
    private static List<string> CheckScopes(
        IEnumerable<string> requested, IReadOnlyCollection<string> already, IReadOnlyCollection<string> callerScopes, List<string> errors)
    {
        var scopes = requested.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();
        if (scopes.Count == 0) errors.Add("Choose at least one permission.");
        foreach (var scope in scopes.Where(s => !already.Contains(s)))
        {
            if (ApiScopes.Known.All(k => k.Key != scope)) errors.Add($"'{scope}' is not a permission.");
            else if (scope == ApiScopes.All && !callerScopes.Contains(ApiScopes.All))
                errors.Add("Only someone who may do everything can make a token for everything its user can do.");
            else if (!ApiScopes.Grants(callerScopes, scope))
                errors.Add($"You cannot grant '{scope}' because you do not hold it yourself.");
        }
        // "Everything" already covers the rest; keeping only it makes the token follow the user's roles.
        return scopes.Contains(ApiScopes.All) ? [ApiScopes.All] : scopes;
    }

    /// <summary>The token a successful sign-in hands to the browser or program.</summary>
    public async Task<SessionDto> CreateSessionAsync(Guid userId, CancellationToken ct)
    {
        var (token, secret) = New(userId, "Signed in", ApiScopes.All, DateTime.UtcNow.Add(SessionLifetime), isSession: true);
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        return new SessionDto { Token = secret, ExpiresAt = token.ExpiresAt!.Value };
    }

    /// <param name="onlyIfOwnedBy">When set, a token of any other user is treated as not existing.</param>
    public async Task RevokeAsync(Guid id, Guid? onlyIfOwnedBy, CancellationToken ct)
    {
        var token = await db.ApiTokens.FirstOrDefaultAsync(t => t.Id == id && (onlyIfOwnedBy == null || t.UserId == onlyIfOwnedBy), ct)
                    ?? throw new NotFoundException("Token");
        token.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Signs a user out everywhere (except one session, when given), for example after a password change.</summary>
    public async Task RevokeSessionsAsync(Guid userId, Guid? exceptTokenId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await db.ApiTokens.Where(t => t.UserId == userId && t.IsSession && t.RevokedAt == null && t.Id != exceptTokenId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
    }

    /// <summary>Who a secret acts as, or null when it is unknown, revoked or expired, or its user is gone or disabled.</summary>
    public async Task<TokenIdentity?> ValidateAsync(string secret, CancellationToken ct)
    {
        if (!secret.StartsWith(SecretPrefix, StringComparison.Ordinal)) return null;
        var hash = Hash(secret);
        var token = await db.ApiTokens.AsNoTracking().FirstOrDefaultAsync(t => t.SecretHash == hash, ct);
        var now = DateTime.UtcNow;
        if (token is null || token.UserId is null || token.RevokedAt is not null || token.ExpiresAt < now) return null;

        var user = await db.Users.AsNoTracking().WithRoles().FirstOrDefaultAsync(u => u.Id == token.UserId, ct);
        if (user is null || user.IsDisabled) return null;

        if (token.LastUsedAt is null || token.LastUsedAt < now.AddMinutes(-1))
        {
            await db.ApiTokens.Where(t => t.Id == token.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now), ct);
        }
        return new TokenIdentity(token.Id, user.Id, user.UserName, user.DisplayName,
            [.. user.Roles.Select(r => r.Role!.Name).Order()],
            ApiScopes.Narrow(AccessRules.ScopesOf(user), AccessRules.Split(token.Scopes)), token.IsSession);
    }

    private static (ApiToken Token, string Secret) New(Guid userId, string name, string scopes, DateTime? expiresAt, bool isSession)
    {
        var secret = SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (new ApiToken
        {
            Id = Guid.NewGuid(), UserId = userId, Name = name, IsSession = isSession,
            Prefix = secret[..(SecretPrefix.Length + 6)], SecretHash = Hash(secret), Scopes = scopes,
            CreatedAt = DateTime.UtcNow, ExpiresAt = expiresAt,
        }, secret);
    }

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static ApiTokenDto ToDto(ApiToken token, string userName) => new()
    {
        Id = token.Id,
        Name = token.Name,
        Prefix = token.Prefix,
        Scopes = AccessRules.Split(token.Scopes),
        CreatedAt = token.CreatedAt,
        ExpiresAt = token.ExpiresAt,
        LastUsedAt = token.LastUsedAt,
        RevokedAt = token.RevokedAt,
        UserId = token.UserId,
        UserName = userName,
    };
}
