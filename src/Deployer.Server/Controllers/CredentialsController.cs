using Deployer.Core;
using Deployer.Shared;
using Deployer.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

[ApiController, Route("api/credentials")]
public sealed class CredentialsController(CredentialService credentials) : ControllerBase
{
    [HttpGet, RequireScope(ApiScopes.CredentialsRead)]
    public Task<List<CredentialDto>> List(CancellationToken ct) => credentials.ListAsync(ct);

    [HttpGet("{id:guid}"), RequireScope(ApiScopes.CredentialsRead)]
    public Task<CredentialDto> Get(Guid id, CancellationToken ct) => credentials.GetAsync(id, ct);

    [HttpPost, RequireScope(ApiScopes.CredentialsWrite)]
    public Task<CredentialDto> Create(CredentialDto dto, CancellationToken ct) => credentials.SaveAsync(null, dto, ct);

    [HttpPut("{id:guid}"), RequireScope(ApiScopes.CredentialsWrite)]
    public Task<CredentialDto> Update(Guid id, CredentialDto dto, CancellationToken ct) => credentials.SaveAsync(id, dto, ct);

    [HttpDelete("{id:guid}"), RequireScope(ApiScopes.CredentialsWrite)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await credentials.DeleteAsync(id, ct);
        return NoContent();
    }
}
