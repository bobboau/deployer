using Deployer.Core;
using Deployer.Server.Auth;
using Deployer.Shared;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

/// <summary>
/// Live choices for form fields marked Lookup in the catalog, by what the field belongs to. These read
/// from the provider with stored credentials, so they need the scope that editing that thing needs.
/// </summary>
[ApiController, Route("api/lookups")]
public sealed class LookupsController(LookupService lookups) : ControllerBase
{
    [HttpPost("source"), RequireScope(ApiScopes.ProjectsWrite)]
    public Task<LookupResultDto> Source(LookupRequest request, CancellationToken ct) => lookups.SourceAsync(request, ct);

    [HttpPost("target"), RequireScope(ApiScopes.ProjectsWrite)]
    public Task<LookupResultDto> Target(LookupRequest request, CancellationToken ct) => lookups.TargetAsync(request, ct);

    [HttpPost("step"), RequireScope(ApiScopes.ProjectsWrite)]
    public Task<LookupResultDto> Step(LookupRequest request, CancellationToken ct) => lookups.StepAsync(request, ct);

    [HttpPost("hosting"), RequireScope(ApiScopes.HostingWrite)]
    public Task<LookupResultDto> Hosting(LookupRequest request, CancellationToken ct) => lookups.HostingAsync(request, ct);
}
