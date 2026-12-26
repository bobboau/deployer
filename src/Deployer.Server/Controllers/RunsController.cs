using Deployer.Core;
using Deployer.Core.Engine;
using Deployer.Shared;
using Deployer.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

[ApiController, Route("api")]
public sealed class RunsController(RunService runs, ProjectService projects) : ControllerBase
{
    [HttpPost("operations/{operationId:guid}/runs"), RequireScope(ApiScopes.RunsWrite)]
    public Task<RunDto> Start(Guid operationId, CancellationToken ct) => runs.StartAsync(operationId, ct, User.Identity?.Name);

    [HttpGet("operations/{operationId:guid}/runs"), RequireScope(ApiScopes.RunsRead)]
    public Task<List<RunSummaryDto>> List(Guid operationId, CancellationToken ct, int limit = 15) => runs.ListAsync(operationId, limit, ct);

    [HttpGet("projects/{projectId:guid}/runs"), RequireScope(ApiScopes.RunsRead)]
    public Task<List<RunSummaryDto>> ListForProject(Guid projectId, CancellationToken ct, int limit = 30) => runs.ListForProjectAsync(projectId, limit, ct);

    [HttpGet("runs/{id:guid}"), RequireScope(ApiScopes.RunsRead)]
    public Task<RunDto> Get(Guid id, CancellationToken ct) => runs.GetAsync(id, ct);

    [HttpPost("runs/{id:guid}/input"), RequireScope(ApiScopes.RunsWrite)]
    public Task<RunDto> SubmitInput(Guid id, SubmitInputRequest request, CancellationToken ct) => runs.SubmitInputAsync(id, request.Value, ct);

    [HttpPost("runs/{id:guid}/cancel"), RequireScope(ApiScopes.RunsWrite)]
    public Task<RunDto> Cancel(Guid id, CancellationToken ct) => runs.CancelAsync(id, ct);
}
