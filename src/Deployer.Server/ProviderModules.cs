using Deployer.Providers.Azure;
using Deployer.Providers.FDroid;
using Deployer.Providers.Forgejo;
using Deployer.Providers.GitHub;
using Deployer.Providers.HandOff;
using Deployer.Providers.SqlServer;

namespace Deployer.Server;

/// <summary>
/// THE ONLY PLACE in the host that names a concrete provider. Supporting another code host or cloud means
/// adding a Deployer.Providers.* project and one line here; nothing else in Server, Core, Data, Shared
/// or Client changes. tests/Deployer.Tests/ArchitectureTests.cs enforces this.
/// </summary>
public static class ProviderModules
{
    public static IServiceCollection AddProviderModules(this IServiceCollection services) => services
        .AddGitHubProvider()
        .AddAzureProviders()
        .AddSqlServerProviders()
        .AddForgejoProvider()
        .AddHandOffProviders()
        .AddFDroidProviders();
}
