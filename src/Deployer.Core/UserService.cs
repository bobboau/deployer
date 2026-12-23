using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Users, and signing in. A user can do what their roles allow and nothing else. Passwords are stored only
/// as salted hashes (<see cref="PasswordHasher"/>) and there are no rules about their content.
/// </summary>
public sealed class UserService(DeployerDbContext db, ApiTokenService tokens)
{
    // Checked against when the user name is unknown, so a wrong name takes as long as a wrong password.
    private static readonly string NobodysHash = PasswordHasher.Hash(Guid.NewGuid().ToString());

    public async Task<List<UserDto>> ListAsync(CancellationToken ct) =>
        [.. (await db.Users.AsNoTracking().Include(u => u.Roles).OrderBy(u => u.UserName).ToListAsync(ct)).Select(ToDto)];

    public async Task<UserDto> SaveAsync(Guid? id, UserDto dto, CancellationToken ct)
    {
        var userName = dto.UserName.Trim();
        var errors = new List<string>();
        if (userName.Length == 0) errors.Add("User name is required.");
        if (userName.Length > 100) errors.Add("User name is too long.");
        if (id is null && string.IsNullOrEmpty(dto.Password)) errors.Add("A new user needs a password.");
        if (userName.Length > 0 && await db.Users.AnyAsync(u => u.Id != id && u.UserName.ToLower() == userName.ToLower(), ct))
            errors.Add($"There is already a user named '{userName}'.");
        var roleIds = dto.RoleIds.Distinct().ToList();
        if (await db.Roles.CountAsync(r => roleIds.Contains(r.Id), ct) != roleIds.Count) errors.Add("One of the chosen roles does not exist.");
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        User user;
        if (id is null)
        {
            user = new User { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow };
            db.Users.Add(user);
        }
        else
        {
            user = await db.Users.Include(u => u.Roles).FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException("User");
        }
        var wasPermitted = id is not null && !user.IsDisabled;
        user.UserName = userName;
        user.DisplayName = dto.DisplayName.Trim();
        user.IsDisabled = dto.IsDisabled;
        var passwordChanged = !string.IsNullOrEmpty(dto.Password);
        if (passwordChanged) user.PasswordHash = PasswordHasher.Hash(dto.Password!);
        user.Roles.RemoveAll(r => !roleIds.Contains(r.RoleId));
        foreach (var roleId in roleIds.Where(r => user.Roles.All(x => x.RoleId != r))) user.Roles.Add(new UserRole { UserId = user.Id, RoleId = roleId });
        await db.SaveChangesAsync(ct);

        if (id is not null) await AccessRules.EnsureAnAdministratorRemainsAsync(db, ct);
        if (wasPermitted && (passwordChanged || user.IsDisabled)) await tokens.RevokeSessionsAsync(user.Id, null, ct);
        await transaction.CommitAsync(ct);
        return ToDto(user);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException("User");
        db.Users.Remove(user);
        await db.SaveChangesAsync(ct);
        await AccessRules.EnsureAnAdministratorRemainsAsync(db, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>True while there are no users at all: the first one is then created without signing in.</summary>
    public async Task<bool> SetupRequiredAsync(CancellationToken ct) => !await db.Users.AnyAsync(ct);

    /// <summary>Creates the first user, as an administrator, and signs them in. Refused once any user exists.</summary>
    public async Task<SessionDto> SetupAsync(SignInRequest request, CancellationToken ct)
    {
        if (!await SetupRequiredAsync(ct)) throw new ValidationFailedException("This server already has users. Sign in instead.");
        var user = await SaveAsync(null, new UserDto { UserName = request.UserName, Password = request.Password, RoleIds = [Role.AdministratorId] }, ct);
        return await tokens.CreateSessionAsync(user.Id, ct);
    }

    /// <summary>A session for the user, or null when the name, the password or the account's state says no.</summary>
    public async Task<SessionDto?> SignInAsync(SignInRequest request, CancellationToken ct)
    {
        var name = request.UserName.Trim().ToLower();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == name, ct);
        var matches = PasswordHasher.Verify(request.Password, user?.PasswordHash ?? NobodysHash);
        if (user is null || !matches || user.IsDisabled)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), ct); // makes guessing slow
            return null;
        }
        user.LastSignInAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return await tokens.CreateSessionAsync(user.Id, ct);
    }

    /// <param name="keepTokenId">The session making the change; every other session of the user is ended.</param>
    public async Task ChangePasswordAsync(Guid userId, ChangePasswordRequest request, Guid? keepTokenId, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct) ?? throw new NotFoundException("User");
        if (!PasswordHasher.Verify(request.CurrentPassword, user.PasswordHash)) throw new ValidationFailedException("The current password is not right.");
        if (string.IsNullOrEmpty(request.NewPassword)) throw new ValidationFailedException("Enter a new password.");
        user.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        await db.SaveChangesAsync(ct);
        await tokens.RevokeSessionsAsync(userId, keepTokenId, ct);
    }

    /// <summary>For the server's command line: sets a password without knowing the old one.</summary>
    public async Task ResetPasswordAsync(string userName, string password, CancellationToken ct)
    {
        var name = userName.Trim().ToLower();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == name, ct) ?? throw new NotFoundException($"User '{userName}'");
        if (string.IsNullOrEmpty(password)) throw new ValidationFailedException("Enter a new password.");
        user.PasswordHash = PasswordHasher.Hash(password);
        await db.SaveChangesAsync(ct);
        await tokens.RevokeSessionsAsync(user.Id, null, ct);
    }

    public async Task<UserDto?> FindAsync(string userName, CancellationToken ct)
    {
        var name = userName.Trim().ToLower();
        return await db.Users.AsNoTracking().Include(u => u.Roles).FirstOrDefaultAsync(u => u.UserName.ToLower() == name, ct) is { } user ? ToDto(user) : null;
    }

    private static UserDto ToDto(User user) => new()
    {
        Id = user.Id,
        UserName = user.UserName,
        DisplayName = user.DisplayName,
        IsDisabled = user.IsDisabled,
        RoleIds = [.. user.Roles.Select(r => r.RoleId)],
        CreatedAt = user.CreatedAt,
        LastSignInAt = user.LastSignInAt,
    };
}
