using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Providers.Azure;

/// <summary>
/// Azure as a hosting service. One connection is one subscription and the identity used to act in it.
/// What is deployed to inside the subscription is described by the target types (AzureAppServiceProvider, …).
/// </summary>
public sealed class AzureHostingProvider(IHttpClientFactory http) : IHostingProvider
{
    public const string Key = "azure";
    internal const string Subscription = "subscriptionId";
    private const string SubscriptionName = "subscriptionName";
    internal const string ArmUrl = "https://management.azure.com";

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Azure",
        Description = "An Azure subscription and the identity used to deploy into it.",
        CredentialTypeKeys = AzureAuthentication.CredentialTypeKeys,
        Fields =
        [
            new()
            {
                Key = Subscription, Label = "Subscription", Required = true, Lookup = true, StoreLabelAs = SubscriptionName,
                Help = "Choose a credential first to list the subscriptions it can see, or paste a subscription ID.",
            },
            new() { Key = SubscriptionName, Label = "Subscription name", Kind = FieldKind.Hidden },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) =>
        config.GetValueOrDefault(SubscriptionName) is { Length: > 0 } name ? name : $"Subscription {config.GetValueOrDefault(Subscription)}";

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext connection, string fieldKey, CancellationToken ct)
    {
        if (fieldKey != Subscription) return [];
        var token = await AzureAuthentication.GetTokenAsync(connection.Credential, AzureAuthentication.ManagementScope, ct);
        var subscriptions = await ListAsync(http, token, "/subscriptions?api-version=2022-12-01", ct);
        return [.. subscriptions
            .Select(s => new FieldOption(Text(s, "subscriptionId") ?? "", Text(s, "displayName") ?? "", Text(s, "subscriptionId")))
            .Where(o => o.Value.Length > 0).OrderBy(o => o.Label)];
    }

    /// <summary>Reads every item of an Azure Resource Manager list, following its paging links.</summary>
    internal static async Task<List<JsonElement>> ListAsync(IHttpClientFactory http, string token, string path, CancellationToken ct)
    {
        var items = new List<JsonElement>();
        var url = ArmUrl + path;
        for (var page = 0; url is not null && page < 20; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.CreateClient(AzureModule.HttpClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new ProviderException(response.StatusCode switch
                {
                    HttpStatusCode.Forbidden => "Signed in, but this identity is not allowed to list that.",
                    HttpStatusCode.NotFound => "Azure found nothing there. Check the values chosen so far.",
                    _ => $"Azure answered {(int)response.StatusCode} when asked for the list.",
                });
            }
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (body.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
                items.AddRange(value.EnumerateArray().Select(e => e.Clone()));
            url = Text(body.RootElement, "nextLink");
        }
        return items;
    }

    internal static string? Text(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element)) return null;
        }
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    public async Task<ProviderTestResult> TestAsync(ProviderContext connection, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(connection.Credential, AzureAuthentication.ManagementScope, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{ArmUrl}/subscriptions/{Uri.EscapeDataString(connection.Require(Subscription))}?api-version=2022-12-01");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.CreateClient(AzureModule.HttpClientName).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return new ProviderTestResult(false, response.StatusCode switch
            {
                HttpStatusCode.NotFound => "Signed in, but Azure has no such subscription, or this identity cannot see it.",
                HttpStatusCode.Forbidden => "Signed in, but this identity has no access to the subscription.",
                _ => $"Signed in, but Azure answered {(int)response.StatusCode} when asked about the subscription.",
            });
        }
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var name = body.RootElement.TryGetProperty("displayName", out var value) ? value.GetString() : null;
        return new ProviderTestResult(true, $"Signed in and found subscription '{name}'.");
    }
}
