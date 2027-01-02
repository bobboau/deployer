using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
        services.AddSingleton<IDataProvider>(s => s.GetRequiredService<SqlServerDatabaseProvider>());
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
                      + "a login that can only read is enough and safest. Running scripts needs a login that may change "
                      + "the database, and replacing a database with a copy needs one that may create and drop databases.",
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
    public const string TrustCertificate = "trustCertificate";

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
            TrustServerCertificate = bool.TryParse(connection.Get(TrustCertificate), out var trust) && trust,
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
            new()
            {
                Key = SqlServerConnections.TrustCertificate, Label = "Trust the server's certificate", Kind = FieldKind.Boolean,
                Help = "On: the server's certificate is accepted without being checked. Only for a server on your own "
                       + "network that has a certificate it made itself; leave it off for a hosted database service.",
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

public sealed partial class SqlServerDatabaseProvider : IDeploymentProvider, IExportProvider, IDataProvider
{
    public const string Key = "sql-server-database";
    private const string Database = "database";
    private const string Replaceable = "replaceable";

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Database",
        HostingProviderKey = SqlServerHostingProvider.Key,
        Description = "One database on the connection's server. It can be exported to a file (a BACPAC: structure "
                      + "and data, restorable on any SQL Server), queried, changed by scripts and, when its settings "
                      + "allow, replaced with a copy of another database. No build can be deployed to it.",
        Fields =
        [
            new()
            {
                Key = Database, Label = "Database", Required = true, Lookup = true,
                Help = "Listed when the login may see the server's databases; otherwise type the name.",
            },
            new()
            {
                Key = Replaceable, Label = "May be replaced with a copy", Kind = FieldKind.Boolean,
                Help = "On: a 'Replace with a copy' step may overwrite this database with a copy of another one, losing "
                       + "everything in it. Leave it off for any database whose content matters.",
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

    public async Task<JsonArray> QueryAsync(DeploymentContext context, string query, CancellationToken ct)
    {
        var database = context.Require(Database);
        try
        {
            await using var connection = new SqlConnection(SqlServerConnections.For(context.Connection, database));
            await connection.OpenAsync(ct);
            // Whatever the query does is rolled back: asking must never change the database.
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            var rows = new JsonArray();
            await using (var command = new SqlCommand(query, connection, transaction) { CommandTimeout = 300 })
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    var row = new JsonObject();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        var name = reader.GetName(i) is { Length: > 0 } column ? column : $"column{i + 1}";
                        row[name] = reader.IsDBNull(i) ? null : Json(reader.GetValue(i));
                    }
                    rows.Add(row);
                }
                // Only the first result is kept, but an error in a later statement arrives with a later one.
                while (await reader.NextResultAsync(ct)) { }
            }
            // The rollback only undoes what is still inside the transaction. A file that commits or rolls it
            // back itself has stepped outside it, and whatever it did after that is kept.
            await using (var check = new SqlCommand("SELECT @@TRANCOUNT", connection) { CommandTimeout = 30 })
            {
                try { check.Transaction = transaction; }
                catch (InvalidOperationException) { throw Escaped(database); }
                if (Convert.ToInt32(await check.ExecuteScalarAsync(CancellationToken.None)) != 1) throw Escaped(database);
            }
            await transaction.RollbackAsync(CancellationToken.None);
            return rows;
        }
        catch (SqlException ex)
        {
            throw new ProviderException($"The query on '{database}' failed. {SqlServerConnections.Explain(ex)}", ex);
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
        {
            // The client library notices by itself when the server ended the transaction under it.
            throw new ProviderException(Escaped(database).Message, ex);
        }
    }

    private static ProviderException Unbalanced(string database) => new(
        $"The script for '{database}' ended the transaction it was run in: it commits or rolls back more than it begins. "
        + "Part of what it did may have been kept; check the database. A script like that cannot be run as all or nothing.");

    private static ProviderException Escaped(string database) => new(
        $"The query file for '{database}' ended the transaction it was run in (it commits or rolls back by itself), so "
        + "what it did may have been kept. A query file must only ask; use 'Run script on data' for changes.");

    private static JsonNode? Json(object value) => value switch
    {
        bool b => JsonValue.Create(b),
        byte or short or int or long => JsonValue.Create(Convert.ToInt64(value)),
        decimal d => JsonValue.Create(d),
        float or double => JsonValue.Create(Convert.ToDouble(value)),
        DateTime at => JsonValue.Create(at.ToString("yyyy-MM-ddTHH:mm:ss.fffffff")),
        byte[] bytes => JsonValue.Create(Convert.ToHexString(bytes)),
        _ => JsonValue.Create(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)),
    };

    /// <summary>A line that holds only GO ends a batch, as in the tools that ship with SQL Server.</summary>
    [GeneratedRegex(@"^[ \t]*GO[ \t]*(?:--.*)?\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BatchSeparator();

    public async Task RunScriptAsync(DeploymentContext context, string script, bool allOrNothing, Action<string> log, CancellationToken ct)
    {
        var database = context.Require(Database);
        var batches = BatchSeparator().Split(script).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        if (batches.Count == 0) throw new ProviderException("The script is empty.");

        // Messages arrive on the connection's own thread; they are handed to the log from the awaiting flow.
        var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Flush()
        {
            while (messages.TryDequeue(out var message))
            {
                foreach (var line in message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) log(line);
            }
        }

        var at = 0;
        try
        {
            await using var connection = new SqlConnection(SqlServerConnections.For(context.Connection, database));
            connection.InfoMessage += (_, e) => messages.Enqueue(e.Message);
            await connection.OpenAsync(ct);
            // All or nothing: one transaction around every batch. Transactions the script opens and commits
            // itself nest inside it, so nothing is kept until the whole script has run.
            await using var transaction = allOrNothing ? (SqlTransaction)await connection.BeginTransactionAsync(ct) : null;
            if (transaction is not null)
            {
                await using var strict = new SqlCommand("SET XACT_ABORT ON", connection, transaction);
                await strict.ExecuteNonQueryAsync(ct);
            }
            foreach (var batch in batches)
            {
                at++;
                await using var command = new SqlCommand(batch, connection, transaction) { CommandTimeout = 3600 };
                await command.ExecuteNonQueryAsync(ct);
                Flush();
            }
            if (transaction is not null)
            {
                await using (var check = new SqlCommand("SELECT @@TRANCOUNT", connection, transaction) { CommandTimeout = 30 })
                {
                    if (Convert.ToInt32(await check.ExecuteScalarAsync(CancellationToken.None)) != 1) throw Unbalanced(database);
                }
                // Not cancellable: from here the script has either all happened or not at all.
                await transaction.CommitAsync(CancellationToken.None);
            }
            log($"Ran {batches.Count} batch{(batches.Count == 1 ? "" : "es")} on '{database}'.");
        }
        catch (SqlException ex)
        {
            Flush();
            // Closing the connection undoes whatever is still in an open transaction: with "all or nothing"
            // that is the whole script; without it, only what the script's own open transaction covered, and
            // every batch that finished before the failure stays done.
            var kept = allOrNothing
                ? "Nothing the script did was kept."
                : at > 1 ? "What the batches before it did was kept, unless the script's own transaction covered them." : "";
            throw new ProviderException($"The script failed on '{database}' in batch {at} of {batches.Count}. {SqlServerConnections.Explain(ex)} {kept}".TrimEnd(), ex);
        }
        catch (InvalidOperationException ex) when (allOrNothing && ex is not ObjectDisposedException)
        {
            Flush();
            throw new ProviderException(Unbalanced(database).Message, ex);
        }
    }

    public async Task ReplaceWithCopyAsync(DeploymentContext target, DeploymentContext source, Action<string> log, CancellationToken ct)
    {
        var database = target.Require(Database);
        var from = source.Require(Database);
        if (!bool.TryParse(target.Get(Replaceable), out var allowed) || !allowed)
            throw new ProviderException($"'{database}' is not marked as a database that may be replaced with a copy. That is a setting of the environment.");
        if (!string.Equals(target.Connection.Require(SqlServerConnections.Server), source.Connection.Require(SqlServerConnections.Server), StringComparison.OrdinalIgnoreCase))
            throw new ProviderException("A database can only be replaced with a copy of one on the same server.");
        if (string.Equals(database, from, StringComparison.OrdinalIgnoreCase))
            throw new ProviderException($"'{database}' cannot be replaced with a copy of itself.");

        // Everything is done with the login of the database being replaced; the other one is only named.
        var incoming = database + "_incoming";
        var replaced = database + "_replaced";
        try
        {
            await using var master = new SqlConnection(SqlServerConnections.For(target.Connection, "master"));
            await master.OpenAsync(ct);

            async Task Run(string sql, bool mayBeCancelled = true)
            {
                await using var command = new SqlCommand(sql, master) { CommandTimeout = mayBeCancelled ? 0 : 600 };
                await command.ExecuteNonQueryAsync(mayBeCancelled ? ct : CancellationToken.None);
            }
            async Task<object?> Scalar(string sql, params (string Name, object Value)[] parameters)
            {
                await using var command = new SqlCommand(sql, master) { CommandTimeout = 120 };
                foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
                var result = await command.ExecuteScalarAsync(ct);
                return result is DBNull ? null : result;
            }
            async Task<string?> State(string name) =>
                (string?)await Scalar("SELECT state_desc FROM sys.databases WHERE name = @name", ("@name", name));

            if (await State(from) is null) throw new ProviderException($"There is no database '{from}' on the server to copy.");
            // Leftovers of a replacement that did not finish.
            foreach (var leftover in new[] { incoming, replaced })
            {
                if (await State(leftover) is null) continue;
                log($"Removing '{leftover}', left behind by an earlier attempt.");
                await Run($"DROP DATABASE {Quote(leftover)}");
            }

            // Engine edition 5 is the hosted service, which copies a database itself; a server of one's own
            // copies through a backup file.
            var hosted = Convert.ToInt32(await Scalar("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)")) == 5;
            var started = DateTime.UtcNow;
            log($"Copying '{from}' to '{incoming}'.");
            if (hosted)
            {
                await Run($"CREATE DATABASE {Quote(incoming)} AS COPY OF {Quote(from)}");
                var reported = DateTime.UtcNow;
                while (true)
                {
                    var state = await State(incoming);
                    if (state == "ONLINE") break;
                    if (state is null) throw new ProviderException($"The copy of '{from}' did not finish: the server dropped it.");
                    if ((DateTime.UtcNow - reported).TotalSeconds >= 60)
                    {
                        log($"Still copying ({state.ToLowerInvariant()}, {(DateTime.UtcNow - started).TotalMinutes:0} min).");
                        reported = DateTime.UtcNow;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
            else
            {
                await CopyThroughBackupAsync(master, from, incoming, ct);
            }
            log($"Copied in {(DateTime.UtcNow - started).TotalSeconds:0} s.");

            // The swap is a few quick renames. Cancelling the run is honoured up to here and not during them:
            // stopping between two renames would leave the environment without a database under its name.
            ct.ThrowIfCancellationRequested();
            var existed = await State(database) is not null;
            if (existed)
            {
                if (!hosted) await Run($"ALTER DATABASE {Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE", mayBeCancelled: false);
                try
                {
                    await Run($"ALTER DATABASE {Quote(database)} MODIFY NAME = {Quote(replaced)}", mayBeCancelled: false);
                }
                catch (SqlException)
                {
                    if (!hosted) await Run($"ALTER DATABASE {Quote(database)} SET MULTI_USER", mayBeCancelled: false);
                    throw;
                }
            }
            try
            {
                await Run($"ALTER DATABASE {Quote(incoming)} MODIFY NAME = {Quote(database)}", mayBeCancelled: false);
            }
            catch (SqlException) when (existed)
            {
                // Put the old one back under its name rather than leave the environment without a database.
                await Run($"ALTER DATABASE {Quote(replaced)} MODIFY NAME = {Quote(database)}", mayBeCancelled: false);
                if (!hosted) await Run($"ALTER DATABASE {Quote(database)} SET MULTI_USER", mayBeCancelled: false);
                throw;
            }
            if (existed) await Run($"DROP DATABASE {Quote(replaced)}", mayBeCancelled: false);
            log($"'{database}' is now the copy of '{from}'.");
        }
        catch (SqlException ex)
        {
            throw new ProviderException($"Replacing '{database}' with a copy of '{from}' failed. {SqlServerConnections.Explain(ex)}", ex);
        }
    }

    /// <summary>On a server of one's own: a copy-only backup of the source, restored under the new name.</summary>
    private static async Task CopyThroughBackupAsync(SqlConnection master, string from, string incoming, CancellationToken ct)
    {
        async Task<string> Folder(string property)
        {
            await using var command = new SqlCommand($"SELECT CAST(SERVERPROPERTY('{property}') AS nvarchar(4000))", master);
            var folder = await command.ExecuteScalarAsync(ct) as string
                         ?? throw new ProviderException("The server does not say where it keeps its files, so a copy cannot be made.");
            return folder.EndsWith('/') || folder.EndsWith('\\') ? folder : folder + (folder.Contains('\\') ? '\\' : '/');
        }
        var backup = await Folder("InstanceDefaultBackupPath") + "deployer-copy-" + Safe(incoming) + ".bak";
        var data = await Folder("InstanceDefaultDataPath");
        var logs = await Folder("InstanceDefaultLogPath");

        await using (var command = new SqlCommand($"BACKUP DATABASE {Quote(from)} TO DISK = @file WITH COPY_ONLY, INIT, FORMAT", master) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@file", backup);
            await command.ExecuteNonQueryAsync(ct);
        }

        var files = new List<(string Logical, bool IsLog)>();
        await using (var command = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @file", master) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("@file", backup);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                files.Add((reader.GetString(reader.GetOrdinal("LogicalName")), reader.GetString(reader.GetOrdinal("Type")) == "L"));
        }

        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var restore = new SqlCommand { Connection = master, CommandTimeout = 0 };
        var moves = new List<string>();
        foreach (var (file, index) in files.Select((f, i) => (f, i)))
        {
            restore.Parameters.AddWithValue($"@logical{index}", file.Logical);
            restore.Parameters.AddWithValue($"@physical{index}", (file.IsLog ? logs : data) + $"{Safe(incoming)}-{stamp}-{index}" + (file.IsLog ? ".ldf" : ".mdf"));
            moves.Add($"MOVE @logical{index} TO @physical{index}");
        }
        restore.Parameters.AddWithValue("@file", backup);
        restore.CommandText = $"RESTORE DATABASE {Quote(incoming)} FROM DISK = @file WITH {string.Join(", ", moves)}";
        await using (restore) await restore.ExecuteNonQueryAsync(ct);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static string Safe(string name) => new([.. name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')]);
}
