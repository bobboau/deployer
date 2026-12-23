using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>Rules shared by the user, role and token services.</summary>
internal static class AccessRules
{
    public static List<string> Split(string scopes) => [.. scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>A user's permissions: everything their roles grant.</summary>
    public static List<string> ScopesOf(User user) =>
        [.. user.Roles.SelectMany(r => Split(r.Role?.Scopes ?? "")).Distinct()];

    public static IQueryable<User> WithRoles(this IQueryable<User> users) => users.Include(u => u.Roles).ThenInclude(r => r.Role);

    /// <summary>
    /// Call after saving a change to users or roles, inside a transaction: refuses a change that would leave
    /// nobody able to manage the application.
    /// </summary>
    public static async Task EnsureAnAdministratorRemainsAsync(DeployerDbContext db, CancellationToken ct)
    {
        var candidates = await db.Users.AsNoTracking().WithRoles().Where(u => !u.IsDisabled).ToListAsync(ct);
        if (!candidates.Any(u => ScopesOf(u).Contains(ApiScopes.All)))
            throw new ValidationFailedException("That would leave no enabled user with a role that grants everything. Give another user such a role first.");
    }
}
