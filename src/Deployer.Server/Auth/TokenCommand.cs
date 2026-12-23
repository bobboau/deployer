using Deployer.Core;
using Deployer.Shared;

namespace Deployer.Server.Auth;

/// <summary>
/// "Deployer.Server token create --name X --scopes a,b [--days N]": creates an access token directly in the
/// database and prints it. This is how the first token comes to exist on a server that trusts no one yet.
/// </summary>
public static class TokenCommand
{
    public static bool Matches(string[] args) => args is ["token", ..];

    public static async Task<int> RunAsync(WebApplication app, string[] args)
    {
        string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

        if (args is not ["token", "create", ..] || Option("--name") is not { } name)
        {
            Console.Error.WriteLine("Usage: token create --name <name> [--scopes <scope,scope|*>] [--days <n>]");
            Console.Error.WriteLine("Scopes:");
            foreach (var scope in ApiScopes.Known) Console.Error.WriteLine($"  {scope.Key,-18} {scope.Description}");
            return 2;
        }

        await app.MigrateDatabaseAsync();
        await using var scope2 = app.Services.CreateAsyncScope();
        try
        {
            var created = await scope2.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync(new CreateTokenRequest
            {
                Name = name,
                Scopes = [.. (Option("--scopes") ?? ApiScopes.All).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                ExpiresInDays = int.TryParse(Option("--days"), out var days) ? days : null,
            }, [ApiScopes.All], CancellationToken.None);
            Console.Error.WriteLine($"Created token '{created.Token.Name}' with scopes: {string.Join(' ', created.Token.Scopes)}. It is shown only now:");
            Console.WriteLine(created.Secret);
            return 0;
        }
        catch (ValidationFailedException ex)
        {
            foreach (var error in ex.Errors) Console.Error.WriteLine(error);
            return 1;
        }
    }
}
