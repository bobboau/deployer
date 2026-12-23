using Deployer.Core;
using Deployer.Server.Auth;
using Deployer.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

[ApiController, Route("api")]
public sealed class AccessController(ApiTokenService tokens) : ControllerBase
{
    /// <summary>Who the caller is and what it may do. Any valid token may ask.</summary>
    [HttpGet("me"), Authorize]
    public WhoAmIDto Me() => new()
    {
        Name = User.Identity?.Name ?? "",
        Scopes = ApiAuthentication.ScopesOf(User),
        IsLocal = User.HasClaim(ApiAuthentication.LocalClaim, "true"),
        KnownScopes = ApiScopes.Known,
    };

    [HttpGet("tokens"), RequireScope(ApiScopes.TokensManage)]
    public Task<List<ApiTokenDto>> List(CancellationToken ct) => tokens.ListAsync(ct);

    /// <summary>Creates a token. The secret is in the answer and nowhere else, ever.</summary>
    [HttpPost("tokens"), RequireScope(ApiScopes.TokensManage)]
    public Task<CreatedTokenDto> Create(CreateTokenRequest request, CancellationToken ct) =>
        tokens.CreateAsync(request, ApiAuthentication.ScopesOf(User), ct);

    [HttpDelete("tokens/{id:guid}"), RequireScope(ApiScopes.TokensManage)]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        await tokens.RevokeAsync(id, ct);
        return NoContent();
    }
}
