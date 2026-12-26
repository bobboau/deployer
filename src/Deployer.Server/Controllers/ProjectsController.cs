using Deployer.Core;
using Deployer.Core.Engine;
using Deployer.Shared;
using Deployer.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

[ApiController, Route("api/projects")]
public sealed class ProjectsController(ProjectService projects) : ControllerBase
{
    [HttpGet, RequireScope(ApiScopes.ProjectsRead)]
    public Task<List<ProjectSummaryDto>> List(CancellationToken ct) => projects.ListAsync(ct);

    [HttpGet("{id:guid}"), RequireScope(ApiScopes.ProjectsRead)]
    public Task<ProjectDto> Get(Guid id, CancellationToken ct) => projects.GetAsync(id, ct);

    [HttpPost, RequireScope(ApiScopes.ProjectsWrite)]
    public Task<ProjectDto> Create(ProjectDto dto, CancellationToken ct) => projects.CreateAsync(dto, ct, Editor);

    [HttpPut("{id:guid}"), RequireScope(ApiScopes.ProjectsWrite)]
    public Task<ProjectDto> Update(Guid id, ProjectDto dto, CancellationToken ct) => projects.UpdateAsync(id, dto, ct, Editor);

    /// <summary>
    /// Who is saving. A schedule (or anything a scheduled start depends on) saved by someone who may not
    /// run operations waits until someone who may approves it.
    /// </summary>
    private Editor Editor => new(User.Identity?.Name ?? "", ApiScopes.Grants(ApiAuthentication.ScopesOf(User), ApiScopes.RunsWrite));

    [HttpDelete("{id:guid}"), RequireScope(ApiScopes.ProjectsWrite)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await projects.DeleteAsync(id, ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/environment-status"), RequireScope(ApiScopes.ProjectsRead)]
    public Task<List<EnvironmentStatusDto>> EnvironmentStatus(Guid id, CancellationToken ct) => projects.EnvironmentStatusAsync(id, ct);

    [HttpGet("{id:guid}/deployments"), RequireScope(ApiScopes.ProjectsRead)]
    public Task<List<DeploymentDto>> Deployments(Guid id, CancellationToken ct, int limit = 50) => projects.DeploymentsAsync(id, limit, ct);

    /// <summary>Tries a source configuration before it is saved.</summary>
    [HttpPost("test-source"), RequireScope(ApiScopes.ProjectsWrite)]
    public Task<TestResultDto> TestSource(TestSourceRequest request, CancellationToken ct) => projects.TestSourceAsync(request, ct);

    /// <summary>Tries an environment configuration before it is saved. Does not deploy anything.</summary>
    [HttpPost("test-environment"), RequireScope(ApiScopes.ProjectsWrite)]
    public Task<TestResultDto> TestEnvironment(TestEnvironmentRequest request, CancellationToken ct) => projects.TestEnvironmentAsync(request, ct);
}
