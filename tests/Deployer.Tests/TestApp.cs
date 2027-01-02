using Deployer.Abstractions;
using Deployer.Core;
using Deployer.Core.Engine;
using Deployer.Data;
using Deployer.Data.Sqlite;
using Deployer.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Tests;

/// <summary>The real core on an in-memory SQLite database (created by the real migrations), with fake providers.</summary>
public sealed class TestApp : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _services;

    public FakeSource Source { get; } = new();
    public FakeTarget Target { get; } = new();
    public FakeFiles RemoteFiles { get; } = new();
    public FakeSecretUser SecretUser { get; } = new();
    public FakePublisher Publisher { get; } = new();
    public FakeData Data { get; } = new();

    /// <summary>This test's file area: a folder of its own, removed afterwards.</summary>
    public string Files { get; } = Directory.CreateTempSubdirectory("deployer-test-files-").FullName;

    public TestApp()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<DeployerDbContext>(options =>
            options.UseSqlite(_connection, o => o.MigrationsAssembly(typeof(SqliteDatabase).Assembly.GetName().Name)));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddDeployerCore();
        services.Configure<FileAreaOptions>(o => o.Root = Files);
        services.AddSingleton<ISourceProvider>(Source);
        services.AddSingleton<IHostingProvider, FakeHosting>();
        services.AddSingleton<IDeploymentProvider>(Target);
        services.AddSingleton<IExportProvider, FakeExport>();
        services.AddSingleton<IFileSourceProvider>(RemoteFiles);
        services.AddSingleton<ICredentialType, FakeCredentialType>();
        services.AddSingleton<IOperationStep>(SecretUser);
        services.AddSingleton<IPublishProvider>(Publisher);
        services.AddSingleton<IDataProvider>(Data);
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<DeployerDbContext>().Database.Migrate();
    }

    public async Task<T> Use<TService, T>(Func<TService, Task<T>> action) where TService : notnull
    {
        await using var scope = _services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public Task<CredentialDto> AddCredential() => Use<CredentialService, CredentialDto>(c => c.SaveAsync(null, new CredentialDto
    {
        Name = "Fake login",
        TypeKey = "fake-credential",
        Values = new() { ["account"] = "me", ["password"] = "s3cret" },
    }, default));

    /// <summary>A user with the given roles; an administrator when none are given.</summary>
    public Task<UserDto> AddUser(string name, string password = "pw", Guid[]? roles = null) =>
        Use<UserService, UserDto>(u => u.SaveAsync(null, new UserDto { UserName = name, Password = password, RoleIds = [.. roles ?? [Role.AdministratorId]] }, default));

    public Task<RoleDto> AddRole(string name, params string[] scopes) =>
        Use<RoleService, RoleDto>(r => r.SaveAsync(null, new RoleDto { Name = name, Scopes = [.. scopes] }, default));

    /// <summary>A hosting connection with its own credential: the one place account details live.</summary>
    public async Task<HostingConnectionDto> AddHostingConnection(string account = "acme")
    {
        var credential = await AddCredential();
        return await Use<HostingConnectionService, HostingConnectionDto>(h => h.SaveAsync(null, new HostingConnectionDto
        {
            Name = $"Fake host ({account})",
            ProviderKey = "fake-host",
            Config = new() { ["account"] = account },
            CredentialId = credential.Id,
        }, default));
    }

    /// <summary>Starts a run and executes it until it finishes or pauses, as the worker would.</summary>
    public async Task<RunDto> Start(Guid operationId)
    {
        var run = await Use<RunService, RunDto>(r => r.StartAsync(operationId, default));
        return await Execute(run.Id);
    }

    /// <summary>Every column of the run and its log, as one text: what a secret must never turn up in.</summary>
    public Task<string> EverythingStoredAbout(Guid runId) => Use<DeployerDbContext, string>(async db =>
    {
        var run = await db.Runs.AsNoTracking().FirstAsync(r => r.Id == runId);
        var logs = await db.RunLogs.AsNoTracking().Where(l => l.RunId == runId).Select(l => l.Message).ToListAsync();
        return System.Text.Json.JsonSerializer.Serialize(run) + string.Join("\n", logs);
    });

    public async Task<RunDto> Answer(Guid runId, string value)
    {
        await Use<RunService, RunDto>(r => r.SubmitInputAsync(runId, value, default));
        return await Execute(runId);
    }

    public async Task<RunDto> Execute(Guid runId)
    {
        await Use<RunExecutor, bool>(async e =>
        {
            await e.ExecuteAsync(runId, default);
            return true;
        });
        return await Use<RunService, RunDto>(r => r.GetAsync(runId, default));
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        try { Directory.Delete(Files, recursive: true); } catch (IOException) { }
    }
}
