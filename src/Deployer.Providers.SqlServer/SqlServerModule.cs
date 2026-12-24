using Deployer.Abstractions;
using Deployer.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.SqlServer.Dac;

namespace Deployer.Providers.SqlServer;

/// <summary>
/// SQL Server (and services that speak its protocol) as a place a project has a database: a hosting
/// connection is a server and a login, an environment of the "database" kind is one database on it, and that
/// database can be exported to a file. Nothing is deployed to a database.
/// </summary>
public static class SqlServerModule
{
    public static IServiceCollection AddSqlServerProviders(this IServiceCollection services)
    {
        services.AddSingleton<ICredentialType, DatabaseLoginCredential>();
        services.AddSingleton<IHostingProvider, SqlServerHostingProvider>();
        services.AddSingleton<SqlServerDatabaseProvider>();
        services.AddSingleton<IDeploymentProvider>(s => s.GetRequiredService<SqlServerDatabaseProvider>());
        services.AddSingleton<IExportProvider>(s => s.GetRequiredService<SqlServerDatabaseProvider>());
        return services;
    }
}

public sealed class DatabaseLoginCredential : ICredentialType
{
    public const string Key = "sql-server-login";
    public const string User = "user", Password = "password";

    public CredentialTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "SQL Server login",
        Description = "A user name and password that SQL Server itself checks (SQL authentication). For backups, "
                      + "a login that can only read is enough and safest.",
        Fields =
        [
            new() { Key = User, Label = "User name", Required = true },
            new() { Key = Password, Label = "Password", Kind = FieldKind.Secret, Required = true },
        ],
    };
}

internal static class SqlServerConnections
{
    public const string Server = "server";

    /// <summary>A connection string for the server of a hosting connection; <paramref name="database"/> null means the login's default.</summary>
    public static string For(ProviderContext connection, string? database)
    {
        var login = connection.Credential switch
        {
            { TypeKey: DatabaseLoginCredential.Key } credential => credential,
            null => throw new ProviderException("SQL Server needs a credential: a SQL Server login."),
            _ => throw new ProviderException("The selected credential is not a SQL Server login."),
        };
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = connection.Require(Server),
            UserID = login.Get(DatabaseLoginCredential.User) ?? throw new ProviderException("The login has no user name."),
            Password = login.Get(DatabaseLoginCredential.Password) ?? throw new ProviderException("The login has no password."),
            Encrypt = true,
            ConnectTimeout = 30,
            ApplicationName = "Deployer",
        };
        if (!string.IsNullOrWhiteSpace(database)) builder.InitialCatalog = database;
        return builder.ConnectionString;
    }

    public static async Task<T> QueryAsync<T>(string connectionString, string sql, Func<SqlDataReader, Task<T>> read, CancellationToken ct)
    {
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await read(reader);
        }
        catch (SqlException ex)
        {
            throw new ProviderException(Explain(ex), ex);
        }
    }

    /// <summary>SQL Server's own message, first line only: the rest is client-side detail.</summary>
    public static string Explain(SqlException ex) => "SQL Server said: " + ex.Message.Split('\n')[0].Trim();
}

public sealed class SqlServerHostingProvider : IHostingProvider
{
    public const string Key = "sql-server";

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "SQL Server",
        Description = "A SQL Server, or a database service that speaks its protocol, and the login used on it.",
        CredentialTypeKeys = [DatabaseLoginCredential.Key],
        Fields =
        [
            new()
            {
                Key = SqlServerConnections.Server, Label = "Server", Required = true, Placeholder = "myserver.database.windows.net",
                Help = "The server's address, with ,port after it when it is not 1433. The connection is always encrypted.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) => config.GetValueOrDefault(SqlServerConnections.Server) ?? "";

    public async Task<ProviderTestResult> TestAsync(ProviderContext connection, CancellationToken ct)
    {
        try
        {
            var version = await SqlServerConnections.QueryAsync(SqlServerConnections.For(connection, null),
                "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50))", async r => await r.ReadAsync(ct) ? r.GetString(0) : "?", ct);
            return new ProviderTestResult(true, $"Signed in. Server version {version}.");
        }
        catch (ProviderException ex)
        {
            return new ProviderTestResult(false, ex.Message + " A login that exists only inside one database cannot be "
                + "checked here: save the connection and use 'Test target' on an environment that names the database.");
        }
    }

    public Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext connection, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([]);
}

public sealed class SqlServerDatabaseProvider : IDeploymentProvider, IExportProvider
{
    public const string Key = "sql-server-database";
    private const string Database = "database";

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Database",
        HostingProviderKey = SqlServerHostingProvider.Key,
        Description = "One database on the connection's server. It can be exported to a file (a BACPAC: structure "
                      + "and data, restorable on any SQL Server). Nothing can be deployed to it.",
        Fields =
        [
            new()
            {
                Key = Database, Label = "Database", Required = true, Lookup = true,
                Help = "Listed when the login may see the server's databases; otherwise type the name.",
            },
        ],
    };

    public string TargetTypeKey => Key;
    public string FileExtension => ".bacpac";

    public string Summarize(IReadOnlyDictionary<string, string?> target) => target.GetValueOrDefault(Database) ?? "";

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct)
    {
        if (fieldKey != Database) return [];
        return await SqlServerConnections.QueryAsync(SqlServerConnections.For(context.Connection, null),
            "SELECT name FROM sys.databases WHERE database_id > 4 OR name NOT IN ('master','tempdb','model','msdb') ORDER BY name",
            async reader =>
            {
                var names = new List<FieldOption>();
                while (await reader.ReadAsync(ct)) names.Add(new FieldOption(reader.GetString(0), reader.GetString(0)));
                return (IReadOnlyList<FieldOption>)names.Where(n => n.Value != "master").ToList();
            }, ct);
    }

    public async Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct)
    {
        var database = context.Require(Database);
        var (tables, megabytes) = await SqlServerConnections.QueryAsync(SqlServerConnections.For(context.Connection, database),
            "SELECT (SELECT COUNT(*) FROM sys.tables), (SELECT CAST(SUM(CAST(size AS bigint)) * 8 / 1024 AS int) FROM sys.database_files)",
            async r => await r.ReadAsync(ct) ? (r.GetInt32(0), r.IsDBNull(1) ? 0 : r.GetInt32(1)) : (0, 0), ct);
        return new ProviderTestResult(true, $"Signed in to '{database}': {tables} tables, {megabytes} MB allocated.");
    }

    public Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct) =>
        Task.FromResult(new DeploymentOutcome(false, "A database is not something a build can be deployed to."));

    public async Task ExportAsync(DeploymentContext context, string filePath, Action<string> log, CancellationToken ct)
    {
        var database = context.Require(Database);
        var services = new DacServices(SqlServerConnections.For(context.Connection, database));
        services.Message += (_, e) =>
        {
            if (e.Message.MessageType != DacMessageType.Message) log(e.Message.Message);
        };
        services.ProgressChanged += (_, e) =>
        {
            if (e.Status == DacOperationStatus.Completed) log(e.Message);
        };
        try
        {
            // The library works synchronously and can take a long time; keep it off the caller's thread.
            await Task.Run(() => services.ExportBacpac(filePath, database, cancellationToken: ct), ct);
        }
        catch (DacServicesException ex)
        {
            var cause = ex.InnerException is SqlException sql ? SqlServerConnections.Explain(sql) : ex.Message;
            throw new ProviderException($"The export of '{database}' failed. {cause}", ex);
        }
    }
}
