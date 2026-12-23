using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Deployer.Data.Sqlite;

public static class SqliteDatabase
{
    public const string ProviderName = "Sqlite";

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseSqlite(connectionString, o => o.MigrationsAssembly(typeof(SqliteDatabase).Assembly.GetName().Name));
}

/// <summary>Lets <c>dotnet ef migrations add</c> run against this project alone. No database is contacted.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<DeployerDbContext>
{
    public DeployerDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<DeployerDbContext>();
        SqliteDatabase.Configure(options, "Data Source=design-time.db");
        return new DeployerDbContext(options.Options);
    }
}
