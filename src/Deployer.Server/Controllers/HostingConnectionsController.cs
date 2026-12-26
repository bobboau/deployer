using Deployer.Core;
using Deployer.Server.Auth;
using Deployer.Shared;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

[ApiController, Route("api/hosting-connections")]
public sealed class HostingConnectionsController(HostingConnectionService connections) : ControllerBase
{
    [HttpGet, RequireScope(ApiScopes.HostingRead)]
    public Task<List<HostingConnectionDto>> List(CancellationToken ct) => connections.ListAsync(ct);

    [HttpGet("{id:guid}"), RequireScope(ApiScopes.HostingRead)]
    public Task<HostingConnectionDto> Get(Guid id, CancellationToken ct) => connections.GetAsync(id, ct);

    [HttpPost, RequireScope(ApiScopes.HostingWrite)]
    public Task<HostingConnectionDto> Create(HostingConnectionDto dto, CancellationToken ct) => connections.SaveAsync(null, dto, ct, Editor);

    [HttpPut("{id:guid}"), RequireScope(ApiScopes.HostingWrite)]
    public Task<HostingConnectionDto> Update(Guid id, HostingConnectionDto dto, CancellationToken ct) => connections.SaveAsync(id, dto, ct, Editor);

    private Editor Editor => new(User.Identity?.Name ?? "", ApiScopes.Grants(ApiAuthentication.ScopesOf(User), ApiScopes.RunsWrite));

    [HttpDelete("{id:guid}"), RequireScope(ApiScopes.HostingWrite)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await connections.DeleteAsync(id, ct);
        return NoContent();
    }

    /// <summary>Tries a connection's settings and credential before it is saved.</summary>
    [HttpPost("test"), RequireScope(ApiScopes.HostingWrite)]
    public Task<TestResultDto> Test(TestSourceRequest request, CancellationToken ct) => connections.TestAsync(request, ct);
}
