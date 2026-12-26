using Deployer.Core;
using Deployer.Core.Engine;
using Deployer.Shared;
using Deployer.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

[ApiController, Route("api")]
public sealed class RunsController(RunService runs, ProjectService projects) : ControllerBase
{
    /// <summary>
    /// Approves an operation's waiting schedule, so that it starts runs again. Send the version from the
    /// operation's scheduleApproval: it names what was looked at, and the call is refused if that changed.
    /// Approving lets the operation run unattended, which is why it needs the permission to run.
    /// </summary>
    [HttpPost("operations/{operationId:guid}/schedule/approve"), RequireScope(ApiScopes.RunsWrite)]
    public Task<ProjectDto> ApproveSchedule(Guid operationId, ApproveScheduleRequest request, CancellationToken ct) =>
        projects.ApproveScheduleAsync(operationId, request.Version, User.Identity?.Name ?? "", ct);

    /// <summary>Rejects an operation's waiting schedule: the schedule is turned off.</summary>
    [HttpPost("operations/{operationId:guid}/schedule/reject"), RequireScope(ApiScopes.RunsWrite)]
    public Task<ProjectDto> RejectSchedule(Guid operationId, CancellationToken ct) => projects.RejectScheduleAsync(operationId, ct);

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
