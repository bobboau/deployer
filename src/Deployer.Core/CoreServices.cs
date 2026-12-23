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
        services.AddSingleton<EnvironmentLocks>();
        services.AddSingleton<RunLog>();
        services.AddHostedService<RunWorker>();

        services.AddScoped<CredentialService>();
        services.AddScoped<ProjectService>();
        services.AddScoped<HostingConnectionService>();
        services.AddScoped<LookupService>();
        services.AddScoped<RunService>();
        services.AddScoped<ApiTokenService>();
        services.AddScoped<UserService>();
        services.AddScoped<RoleService>();
        services.AddScoped<RunExecutor>();

        services.AddSingleton<IOperationStep, ListReleasesStep>();
        services.AddSingleton<IOperationStep, ListBuildsStep>();
        services.AddSingleton<IOperationStep, ListTagsStep>();
        services.AddSingleton<IOperationStep, SelectStep>();
        services.AddSingleton<IOperationStep, ConfirmStep>();
        services.AddSingleton<IOperationStep, DeployArtifactStep>();
        services.AddSingleton<IOperationStep, RequireDeployedStep>();
        services.AddSingleton<IOperationStep, ListDeployedStep>();
        return services;
    }
}
