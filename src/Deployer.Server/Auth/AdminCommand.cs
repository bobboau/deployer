using Deployer.Core;
using Deployer.Shared;

namespace Deployer.Server.Auth;

/// <summary>
/// Administration from the server's own command line, for when nobody can sign in (a lost password) or a
/// program needs an account without anyone clicking through the UI:
/// <code>
/// Deployer.Server user create --name X --password P [--display D] [--role R]   (role defaults to Administrator)
/// Deployer.Server user password --name X --password P
/// Deployer.Server token create --user X --name N [--scopes a,b|*] [--days N]    (prints the token)
/// </code>
/// These work directly on the database, so being able to run them is being an administrator.
/// </summary>
public static class AdminCommand
{
    public static bool Matches(string[] args) => args is ["user" or "token", ..];

    public static async Task<int> RunAsync(WebApplication app, string[] args)
    {
        string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

        await app.MigrateDatabaseAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserService>();
        try
        {
            switch (args)
            {
                case ["user", "create", ..] when Option("--name") is { } name && Option("--password") is { } password:
                {
                    var roleName = Option("--role") ?? "Administrator";
                    var roles = await scope.ServiceProvider.GetRequiredService<RoleService>().ListAsync(default);
                    var role = roles.FirstOrDefault(r => string.Equals(r.Name, roleName, StringComparison.OrdinalIgnoreCase))
                               ?? throw new ValidationFailedException($"There is no role named '{roleName}'. Roles: {string.Join(", ", roles.Select(r => r.Name))}.");
                    var user = await users.SaveAsync(null, new UserDto { UserName = name, DisplayName = Option("--display") ?? "", Password = password, RoleIds = [role.Id] }, default);
                    Console.Error.WriteLine($"Created user '{user.UserName}' with the role {role.Name}.");
                    return 0;
                }
                case ["user", "password", ..] when Option("--name") is { } name && Option("--password") is { } password:
                    await users.ResetPasswordAsync(name, password, default);
                    Console.Error.WriteLine($"Password changed for '{name}'. Their sessions were ended.");
                    return 0;
                case ["token", "create", ..] when Option("--user") is { } userName && Option("--name") is { } name:
                {
                    var user = await users.FindAsync(userName, default) ?? throw new NotFoundException($"User '{userName}'");
                    var created = await scope.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync(new CreateTokenRequest
                    {
                        Name = name,
                        UserId = user.Id,
                        Scopes = [.. (Option("--scopes") ?? ApiScopes.All).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                        ExpiresInDays = int.TryParse(Option("--days"), out var days) ? days : null,
                    }, null, [ApiScopes.All], default);
                    Console.Error.WriteLine($"Created token '{created.Token.Name}' acting as {user.UserName}, limited to: {string.Join(' ', created.Token.Scopes)}. It is shown only now:");
                    Console.WriteLine(created.Secret);
                    return 0;
                }
                default:
                    Console.Error.WriteLine("Usage:");
                    Console.Error.WriteLine("  user create --name <name> --password <password> [--display <full name>] [--role <role>]");
                    Console.Error.WriteLine("  user password --name <name> --password <password>");
                    Console.Error.WriteLine("  token create --user <name> --name <what it is for> [--scopes <a,b|*>] [--days <n>]");
                    Console.Error.WriteLine("Permissions (scopes):");
                    foreach (var known in ApiScopes.Known) Console.Error.WriteLine($"  {known.Key,-18} {known.Description}");
                    return 2;
            }
        }
        catch (ValidationFailedException ex)
        {
            foreach (var error in ex.Errors) Console.Error.WriteLine(error);
            return 1;
        }
        catch (NotFoundException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
