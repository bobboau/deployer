using System.Security.Cryptography;
using System.Text;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Access tokens for the API. A token is a random secret shown once at creation; only its SHA-256 is kept,
/// so a copy of the database does not yield usable tokens. Each token carries the scopes it may use.
/// </summary>
public sealed class ApiTokenService(DeployerDbContext db)
{
    public const string SecretPrefix = "dpl_";

    public async Task<List<ApiTokenDto>> ListAsync(CancellationToken ct) =>
        [.. (await db.ApiTokens.AsNoTracking().OrderByDescending(t => t.CreatedAt).ToListAsync(ct)).Select(ToDto)];

    /// <param name="grantable">The scopes the creator holds. A token can never be given more than its creator has.</param>
    public async Task<CreatedTokenDto> CreateAsync(CreateTokenRequest request, IReadOnlyCollection<string> grantable, CancellationToken ct)
    {
        var scopes = request.Scopes.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Name)) errors.Add("Name is required.");
        if (scopes.Count == 0) errors.Add("Choose at least one scope.");
        foreach (var scope in scopes)
        {
            if (ApiScopes.Known.All(k => k.Key != scope)) errors.Add($"'{scope}' is not a scope.");
            else if (!ApiScopes.Grants(grantable, scope) || (scope == ApiScopes.All && !grantable.Contains(ApiScopes.All)))
                errors.Add($"You cannot grant '{scope}' because you do not hold it yourself.");
        }
        if (request.ExpiresInDays is <= 0) errors.Add("Expiry must be at least one day.");
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        var secret = SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = new ApiToken
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            Prefix = secret[..(SecretPrefix.Length + 6)],
            SecretHash = Hash(secret),
            Scopes = string.Join(' ', scopes),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = request.ExpiresInDays is { } days ? DateTime.UtcNow.AddDays(days) : null,
        };
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync(ct);
        return new CreatedTokenDto { Token = ToDto(token), Secret = secret };
    }

    public async Task RevokeAsync(Guid id, CancellationToken ct)
    {
        var token = await db.ApiTokens.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new NotFoundException("Token");
        token.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The token a secret belongs to, or null when it is unknown, revoked or expired.</summary>
    public async Task<ApiTokenDto?> ValidateAsync(string secret, CancellationToken ct)
    {
        if (!secret.StartsWith(SecretPrefix, StringComparison.Ordinal)) return null;
        var hash = Hash(secret);
        var token = await db.ApiTokens.AsNoTracking().FirstOrDefaultAsync(t => t.SecretHash == hash, ct);
        var now = DateTime.UtcNow;
        if (token is null || token.RevokedAt is not null || token.ExpiresAt < now) return null;

        if (token.LastUsedAt is null || token.LastUsedAt < now.AddMinutes(-1))
        {
            await db.ApiTokens.Where(t => t.Id == token.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now), ct);
        }
        return ToDto(token);
    }

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static ApiTokenDto ToDto(ApiToken token) => new()
    {
        Id = token.Id,
        Name = token.Name,
        Prefix = token.Prefix,
        Scopes = [.. token.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries)],
        CreatedAt = token.CreatedAt,
        ExpiresAt = token.ExpiresAt,
        LastUsedAt = token.LastUsedAt,
        RevokedAt = token.RevokedAt,
    };
}
