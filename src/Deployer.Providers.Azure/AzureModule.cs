using Azure.Core;
using Azure.Identity;
using Deployer.Abstractions;
using Deployer.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Providers.Azure;

public static class AzureModule
{
    internal const string HttpClientName = "Deployer.Providers.Azure";

    /// <summary>
    /// Everything Azure contributes: one hosting provider (a connection is a subscription plus how to sign
    /// in), and one IDeploymentProvider target type per Azure service (App Service is the first).
    /// </summary>
    public static IServiceCollection AddAzureProviders(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(30));
        services.AddSingleton<ICredentialType, AzureServicePrincipalCredential>();
        services.AddSingleton<ICredentialType, AzureAmbientCredential>();
        services.AddSingleton<IHostingProvider, AzureHostingProvider>();
        services.AddSingleton<IDeploymentProvider, AzureAppServiceProvider>();
        services.AddSingleton<AzureStorageProvider>();
        services.AddSingleton<IDeploymentProvider>(s => s.GetRequiredService<AzureStorageProvider>());
        services.AddSingleton<IFileSourceProvider>(s => s.GetRequiredService<AzureStorageProvider>());
        return services;
    }
}

public sealed class AzureServicePrincipalCredential : ICredentialType
{
    public const string Key = "azure-service-principal";
    public const string TenantId = "tenantId", ClientId = "clientId", ClientSecret = "clientSecret";

    public CredentialTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Azure service principal",
        Description = "An Entra ID app registration with a client secret. Give it a role on the target resources that allows deployment, such as Website Contributor on an App Service.",
        Fields =
        [
            new() { Key = TenantId, Label = "Tenant ID", Required = true, Help = "Directory (tenant) ID of the app registration." },
            new() { Key = ClientId, Label = "Client ID", Required = true, Help = "Application (client) ID of the app registration." },
            new() { Key = ClientSecret, Label = "Client secret", Kind = FieldKind.Secret, Required = true },
        ],
    };
}

public sealed class AzureAmbientCredential : ICredentialType
{
    public const string Key = "azure-ambient";
    public const string TenantId = "tenantId", ManagedIdentityClientId = "managedIdentityClientId";

    public CredentialTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Azure identity of this server",
        Description = "Uses whatever Azure identity the Deployer server itself has: its managed identity when hosted in Azure, or the developer's 'az login' when run locally. No secret is stored.",
        Fields =
        [
            new() { Key = TenantId, Label = "Tenant ID", Help = "Only needed when the identity belongs to several tenants." },
            new() { Key = ManagedIdentityClientId, Label = "Managed identity client ID", Help = "Only needed to pick one of several user-assigned managed identities." },
        ],
    };
}

/// <summary>Turns a stored credential into an Azure token. Shared by every Azure deployment provider.</summary>
internal static class AzureAuthentication
{
    public static readonly string[] CredentialTypeKeys = [AzureServicePrincipalCredential.Key, AzureAmbientCredential.Key];

    public const string ManagementScope = "https://management.azure.com/.default";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AccessToken> Tokens = new();

    public static async Task<string> GetTokenAsync(ResolvedCredential? credential, string scope, CancellationToken ct)
    {
        TokenCredential source = credential switch
        {
            { TypeKey: AzureServicePrincipalCredential.Key } => new ClientSecretCredential(
                Require(credential, AzureServicePrincipalCredential.TenantId),
                Require(credential, AzureServicePrincipalCredential.ClientId),
                Require(credential, AzureServicePrincipalCredential.ClientSecret)),
            { TypeKey: AzureAmbientCredential.Key } => new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                TenantId = credential.Get(AzureAmbientCredential.TenantId),
                ManagedIdentityClientId = credential.Get(AzureAmbientCredential.ManagedIdentityClientId),
            }),
            null => throw new ProviderException("Azure needs a credential."),
            _ => throw new ProviderException("The selected credential is not an Azure credential."),
        };

        // One sign-in per identity and scope, not one per request: downloading many files asks many times.
        var cacheKey = credential is null ? null : $"{credential.TypeKey}|{scope}|{string.Join('|', credential.Values.OrderBy(v => v.Key).Select(v => v.Value))}";
        if (cacheKey is not null && Tokens.TryGetValue(cacheKey, out var cached) && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
            return cached.Token;
        try
        {
            var token = await source.GetTokenAsync(new TokenRequestContext([scope]), ct);
            if (cacheKey is not null) Tokens[cacheKey] = token;
            return token.Token;
        }
        catch (AuthenticationFailedException ex)
        {
            // Also covers CredentialUnavailableException. The message is long; its start says what went wrong.
            // The outer message is often only a heading; the cause is in the inner exception.
            var text = ex.InnerException is { } inner && !ex.Message.Contains(inner.Message) ? $"{ex.Message} {inner.Message}" : ex.Message;
            var reason = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            throw new ProviderException("Azure sign-in failed. " + (reason.Length > 400 ? reason[..400] + "…" : reason), ex);
        }
    }

    private static string Require(ResolvedCredential credential, string key) =>
        credential.Get(key) ?? throw new ProviderException($"The Azure credential is missing '{key}'.");
}
