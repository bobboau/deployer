using System.Security.Claims;
using Deployer.Core;
using Deployer.Server.Auth;
using Deployer.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

/// <summary>
/// Signing in and out, who the caller is, and access tokens. The first three actions are the only ones in
/// the API that answer without a token: they are how a caller gets one.
/// </summary>
[ApiController, Route("api")]
public sealed class AccessController(ApiTokenService tokens, UserService users) : ControllerBase
{
    /// <summary>Whether the server still has no users, so that the first one can be created.</summary>
    [HttpGet("setup"), AllowAnonymous]
    public async Task<SetupStateDto> SetupState(CancellationToken ct) => new() { SetupRequired = await users.SetupRequiredAsync(ct) };

    /// <summary>Creates the first user, an administrator, and signs them in. Works only while there are no users.</summary>
    [HttpPost("setup"), AllowAnonymous]
    public Task<SessionDto> Setup(SignInRequest request, CancellationToken ct) => users.SetupAsync(request, ct);

    /// <summary>Signs in with a user name and password. The answer's token is the session: send it as a Bearer token.</summary>
    [HttpPost("session"), AllowAnonymous]
    public async Task<ActionResult<SessionDto>> SignIn(SignInRequest request, CancellationToken ct) =>
        await users.SignInAsync(request, ct) is { } session
            ? session
            : Unauthorized(new ErrorDto(["That user name and password do not match an account that can sign in."]));

    /// <summary>Signs out: ends the session (or revokes the access token) this request was made with.</summary>
    [HttpDelete("session"), Authorize]
    public async Task<IActionResult> SignOutNow(CancellationToken ct)
    {
        if (ApiAuthentication.TokenIdOf(User) is { } tokenId) await tokens.RevokeAsync(tokenId, null, ct);
        return NoContent();
    }

    /// <summary>Who the caller is and what they may do. Anyone signed in may ask.</summary>
    [HttpGet("me"), Authorize]
    public WhoAmIDto Me() => new()
    {
        Name = User.Identity?.Name ?? "",
        DisplayName = User.FindFirstValue(ApiAuthentication.DisplayNameClaim) ?? "",
        UserId = ApiAuthentication.UserIdOf(User),
        Roles = [.. User.FindAll(ClaimTypes.Role).Select(c => c.Value)],
        Scopes = ApiAuthentication.ScopesOf(User),
        IsSession = User.HasClaim(ApiAuthentication.SessionClaim, "true"),
        KnownScopes = ApiScopes.Known,
    };

    /// <summary>Changes the caller's own password. Their other sessions are ended.</summary>
    [HttpPut("me/password"), Authorize]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken ct)
    {
        if (ApiAuthentication.UserIdOf(User) is not { } userId) throw new ValidationFailedException("You are not signed in as a user.");
        if (!User.HasClaim(ApiAuthentication.SessionClaim, "true")) throw new ValidationFailedException("Sign in with your password to change it; an access token cannot.");
        await users.ChangePasswordAsync(userId, request, ApiAuthentication.TokenIdOf(User), ct);
        return NoContent();
    }

    /// <summary>The caller's access tokens; with all=true (needs users:manage) everybody's.</summary>
    [HttpGet("tokens"), RequireScope(ApiScopes.TokensManage)]
    public async Task<ActionResult<List<ApiTokenDto>>> List([FromQuery] bool all, CancellationToken ct)
    {
        if (all && !ManagesUsers) return Forbid();
        return await tokens.ListAsync(all ? null : ApiAuthentication.UserIdOf(User) ?? Guid.Empty, ct);
    }

    /// <summary>Creates a token. The secret is in the answer and nowhere else, ever.</summary>
    [HttpPost("tokens"), RequireScope(ApiScopes.TokensManage)]
    public Task<CreatedTokenDto> Create(CreateTokenRequest request, CancellationToken ct) =>
        tokens.CreateAsync(request, ApiAuthentication.UserIdOf(User), ApiAuthentication.ScopesOf(User), ct);

    /// <summary>
    /// Renames one of the caller's tokens (with users:manage, anybody's) or changes what it is limited to.
    /// The secret does not change. Scopes can be added only if the caller holds them.
    /// </summary>
    [HttpPut("tokens/{id:guid}"), RequireScope(ApiScopes.TokensManage)]
    public Task<ApiTokenDto> Update(Guid id, UpdateTokenRequest request, CancellationToken ct) =>
        tokens.UpdateAsync(id, request, ManagesUsers ? null : ApiAuthentication.UserIdOf(User) ?? Guid.Empty, ApiAuthentication.ScopesOf(User), ct);

    /// <summary>Revokes one of the caller's tokens; with users:manage, anybody's.</summary>
    [HttpDelete("tokens/{id:guid}"), RequireScope(ApiScopes.TokensManage)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        await tokens.RevokeAsync(id, ManagesUsers ? null : ApiAuthentication.UserIdOf(User) ?? Guid.Empty, ct);
        return NoContent();
    }

    private bool ManagesUsers => ApiScopes.Grants(ApiAuthentication.ScopesOf(User), ApiScopes.UsersManage);
}
