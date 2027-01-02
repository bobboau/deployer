using Deployer.Abstractions;
using Deployer.Core.Engine;
using Deployer.Core.Steps;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Core;

public static class CoreServices
{
    /// <summary>
    /// Registers the provider-neutral core. Providers are added separately by the host; the DbContext
    /// (as a factory) and Data Protection must be registered by the host too.
    /// </summary>
    public static IServiceCollection AddDeployerCore(this IServiceCollection services)
    {
        services.AddSingleton<ProviderRegistry>();
        services.AddSingleton<RunQueue>();
        services.AddSingleton<RunCancellation>();
        services.AddSingleton<RunSecrets>();
        services.AddSingleton<EnvironmentLocks>();
        services.AddSingleton<RunLog>();
        services.AddOptions<FileAreaOptions>();
        services.AddSingleton<FileArea>();
        services.AddHostedService<RunWorker>();
        services.AddHostedService<ScheduleWorker>();

        services.AddScoped<CredentialService>();
        services.AddScoped<ApprovalService>();
        services.AddScoped<ProjectService>();
        services.AddScoped<HostingConnectionService>();
        services.AddScoped<LookupService>();
        services.AddScoped<RunService>();
        services.AddScoped<ApiTokenService>();
        services.AddScoped<UserService>();
        services.AddScoped<RoleService>();
        services.AddScoped<RunExecutor>();
        services.AddScoped<Scheduler>();

        services.AddSingleton<IOperationStep, ListReleasesStep>();
        services.AddSingleton<IOperationStep, ListBuildsStep>();
        services.AddSingleton<IOperationStep, ListTagsStep>();
        services.AddSingleton<IOperationStep, ListMergesStep>();
        services.AddSingleton<IOperationStep, DownloadArtifactStep>();
        services.AddSingleton<IOperationStep, SelectStep>();
        services.AddSingleton<IOperationStep, ConfirmStep>();
        services.AddSingleton<IOperationStep, SecretStep>();
        services.AddSingleton<IOperationStep, DeployArtifactStep>();
        services.AddSingleton<IOperationStep, RequireDeployedStep>();
        services.AddSingleton<IOperationStep, ListDeployedStep>();
        services.AddSingleton<IOperationStep, ListPublishVersionsStep>();
        services.AddSingleton<IOperationStep, PublishCommitStep>();
        services.AddSingleton<IOperationStep, ExportToFileStep>();
        services.AddSingleton<IOperationStep, DownloadNewFilesStep>();
        services.AddSingleton<IOperationStep, QueryDataStep>();
        services.AddSingleton<IOperationStep, CompareDataStep>();
        services.AddSingleton<IOperationStep, RunScriptStep>();
        services.AddSingleton<IOperationStep, ReplaceWithCopyStep>();
        services.AddSingleton<IOperationStep, CopyFileStep>();
        services.AddSingleton<IOperationStep, MoveFileStep>();
        services.AddSingleton<IOperationStep, CompressFileStep>();
        services.AddSingleton<IOperationStep, NewestFileStep>();
        services.AddSingleton<IOperationStep, KeepNewestFilesStep>();
        return services;
    }
}
