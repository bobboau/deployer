using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Deployer.Data.MySql;

public static class MySqlDatabase
{
    public const string ProviderName = "MySql";

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseMySQL(connectionString, o => o.MigrationsAssembly(typeof(MySqlDatabase).Assembly.GetName().Name));
}

/// <summary>Lets <c>dotnet ef migrations add</c> run against this project alone. No database is contacted.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<DeployerDbContext>
{
    public DeployerDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<DeployerDbContext>();
        MySqlDatabase.Configure(options, "Server=design-time;Database=deployer;Uid=none;Pwd=none");
        return new DeployerDbContext(options.Options);
    }
}
