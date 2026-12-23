using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Roles: named sets of permissions that users are given. The built-in Administrator role grants everything
/// and cannot be changed; every other role is the administrator's to define.
/// </summary>
public sealed class RoleService(DeployerDbContext db)
{
    public async Task<List<RoleDto>> ListAsync(CancellationToken ct) =>
        [.. (await db.Roles.AsNoTracking().Include(r => r.Users).ToListAsync(ct))
            .OrderByDescending(r => r.IsBuiltIn).ThenBy(r => r.Name).Select(ToDto)];

    public async Task<RoleDto> SaveAsync(Guid? id, RoleDto dto, CancellationToken ct)
    {
        var name = dto.Name.Trim();
        var scopes = dto.Scopes.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();
        var errors = new List<string>();
        if (name.Length == 0) errors.Add("Name is required.");
        if (name.Length > 100) errors.Add("Name is too long.");
        if (name.Length > 0 && await db.Roles.AnyAsync(r => r.Id != id && r.Name.ToLower() == name.ToLower(), ct))
            errors.Add($"There is already a role named '{name}'.");
        errors.AddRange(scopes.Where(s => ApiScopes.Known.All(k => k.Key != s)).Select(s => $"'{s}' is not a permission."));
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        Role role;
        if (id is null)
        {
            role = new Role { Id = Guid.NewGuid() };
            db.Roles.Add(role);
        }
        else
        {
            role = await db.Roles.Include(r => r.Users).FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new NotFoundException("Role");
            if (role.IsBuiltIn) throw new ValidationFailedException($"The {role.Name} role is built in and cannot be changed.");
        }
        role.Name = name;
        role.Description = dto.Description.Trim();
        role.Scopes = string.Join(' ', scopes);
        await db.SaveChangesAsync(ct);
        if (id is not null) await AccessRules.EnsureAnAdministratorRemainsAsync(db, ct);
        await transaction.CommitAsync(ct);
        return ToDto(role);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var role = await db.Roles.Include(r => r.Users).FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new NotFoundException("Role");
        if (role.IsBuiltIn) throw new ValidationFailedException($"The {role.Name} role is built in and cannot be deleted.");
        if (role.Users.Count > 0)
            throw new ValidationFailedException($"{role.Users.Count} user{(role.Users.Count == 1 ? " has" : "s have")} the role '{role.Name}'. Take it away from them first.");
        db.Roles.Remove(role);
        await db.SaveChangesAsync(ct);
    }

    private static RoleDto ToDto(Role role) => new()
    {
        Id = role.Id,
        Name = role.Name,
        Description = role.Description,
        Scopes = AccessRules.Split(role.Scopes),
        IsBuiltIn = role.IsBuiltIn,
        UserCount = role.Users.Count,
    };
}
