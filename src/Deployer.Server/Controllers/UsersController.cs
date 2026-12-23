using Deployer.Core;
using Deployer.Server.Auth;
using Deployer.Shared;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

/// <summary>Users and the roles that give them permissions.</summary>
[ApiController, Route("api")]
public sealed class UsersController(UserService users, RoleService roles) : ControllerBase
{
    [HttpGet("users"), RequireScope(ApiScopes.UsersManage)]
    public Task<List<UserDto>> Users(CancellationToken ct) => users.ListAsync(ct);

    /// <summary>Creates a user. The password may be anything; it is never returned.</summary>
    [HttpPost("users"), RequireScope(ApiScopes.UsersManage)]
    public Task<UserDto> CreateUser(UserDto user, CancellationToken ct) => users.SaveAsync(null, user, ct);

    /// <summary>Changes a user. An empty password keeps the current one.</summary>
    [HttpPut("users/{id:guid}"), RequireScope(ApiScopes.UsersManage)]
    public Task<UserDto> UpdateUser(Guid id, UserDto user, CancellationToken ct) => users.SaveAsync(id, user, ct);

    [HttpDelete("users/{id:guid}"), RequireScope(ApiScopes.UsersManage)]
    public async Task<IActionResult> DeleteUser(Guid id, CancellationToken ct)
    {
        await users.DeleteAsync(id, ct);
        return NoContent();
    }

    [HttpGet("roles"), RequireScope(ApiScopes.UsersManage)]
    public Task<List<RoleDto>> Roles(CancellationToken ct) => roles.ListAsync(ct);

    [HttpPost("roles"), RequireScope(ApiScopes.UsersManage)]
    public Task<RoleDto> CreateRole(RoleDto role, CancellationToken ct) => roles.SaveAsync(null, role, ct);

    [HttpPut("roles/{id:guid}"), RequireScope(ApiScopes.UsersManage)]
    public Task<RoleDto> UpdateRole(Guid id, RoleDto role, CancellationToken ct) => roles.SaveAsync(id, role, ct);

    [HttpDelete("roles/{id:guid}"), RequireScope(ApiScopes.UsersManage)]
    public async Task<IActionResult> DeleteRole(Guid id, CancellationToken ct)
    {
        await roles.DeleteAsync(id, ct);
        return NoContent();
    }
}
