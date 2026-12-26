using Deployer.Abstractions;
using Deployer.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Providers.Forgejo;

public static class ForgejoModule
{
    internal const string HttpClientName = "Deployer.Providers.Forgejo";

    /// <summary>Everything Forgejo contributes to the application. The host calls this and knows nothing else.</summary>
    public static IServiceCollection AddForgejoProvider(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Deployer");
            client.Timeout = TimeSpan.FromMinutes(30); // downloads can be large
        });
        services.AddSingleton<ICredentialType, ForgejoTokenCredential>();
        services.AddSingleton<ISourceProvider, ForgejoSourceProvider>();
        return services;
    }
}

public sealed class ForgejoTokenCredential : ICredentialType
{
    public const string Key = "forgejo-token";
    public const string Token = "token";

    public CredentialTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Forgejo access token",
        Description = "An access token made under Settings → Applications on the Forgejo (or Gitea) server. "
                      + "Reading is enough: give it the 'repository' permission as Read, and 'user' and 'organization' "
                      + "as Read too if owners and repositories should be listed for you.",
        Fields = [new() { Key = Token, Label = "Token", Kind = FieldKind.Secret, Required = true }],
    };
}
