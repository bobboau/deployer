using Deployer.Data;
using Deployer.Data.MySql;
using Deployer.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Server;

/// <summary>
/// Chooses the database engine from configuration: "Database:Provider" (Sqlite or MySql) and
/// "ConnectionStrings:Default". Each engine has its own migrations assembly; the model is shared.
/// </summary>
public static class Database
{
    public static IServiceCollection AddDeployerDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var provider = configuration["Database:Provider"] ?? SqliteDatabase.ProviderName;
        var connectionString = configuration.GetConnectionString("Default")
                               ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured.");

        Action<DbContextOptionsBuilder> configure = provider.ToLowerInvariant() switch
        {
            "sqlite" => options => SqliteDatabase.Configure(options, connectionString),
            "mysql" => options => MySqlDatabase.Configure(options, connectionString),
            _ => throw new InvalidOperationException($"Database:Provider '{provider}' is not supported. Use Sqlite or MySql."),
        };

        // The factory also registers DeployerDbContext itself as a scoped service.
        services.AddDbContextFactory<DeployerDbContext>(configure);
        return services;
    }

    public static async Task MigrateDatabaseAsync(this WebApplication app)
    {
        if (!app.Configuration.GetValue("Database:MigrateOnStartup", true)) return;
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DeployerDbContext>().Database.MigrateAsync();
    }
}
