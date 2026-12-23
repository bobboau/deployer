using Deployer.Abstractions;
using Deployer.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Providers.GitHub;

public static class GitHubModule
{
    internal const string HttpClientName = "Deployer.Providers.GitHub";

    /// <summary>Everything GitHub contributes to the application. The host calls this and knows nothing else.</summary>
    public static IServiceCollection AddGitHubProvider(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Deployer");
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            client.Timeout = TimeSpan.FromMinutes(30); // artifact downloads can be large
        });
        services.AddSingleton<ICredentialType, GitHubTokenCredential>();
        services.AddSingleton<ISourceProvider, GitHubSourceProvider>();
        return services;
    }
}

/// <summary>
/// A personal access token. Further ways to authenticate (for instance a GitHub App installation) are
/// added as further ICredentialType classes, listed in the provider's CredentialTypeKeys.
/// </summary>
public sealed class GitHubTokenCredential : ICredentialType
{
    public const string Key = "github-token";
    public const string Token = "token";

    public CredentialTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "GitHub access token",
        Description = "A personal access token. Fine-grained tokens need read access to Contents, Actions and Metadata of the repository; classic tokens need the 'repo' scope for private repositories.",
        Fields = [new() { Key = Token, Label = "Token", Kind = FieldKind.Secret, Required = true }],
    };
}
