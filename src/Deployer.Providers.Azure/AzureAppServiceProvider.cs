using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Providers.Azure;

/// <summary>
/// Deploys a zip package to an Azure App Service app (or one of its slots) with zip deploy. Looks the app
/// up through Azure Resource Manager, then pushes the package to its deployment (SCM) endpoint using the
/// same Entra ID token, so publishing profiles and SCM basic authentication are not needed.
/// </summary>
public sealed class AzureAppServiceProvider(IHttpClientFactory http) : IDeploymentProvider
{
    private const string ResourceGroup = "resourceGroup", App = "appName", Slot = "slot", Timeout = "timeoutMinutes";
    private const string ApiVersion = "2023-12-01";

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = "azure-app-service",
        DisplayName = "App Service",
        HostingProviderKey = AzureHostingProvider.Key,
        Description = "Zip-deploys a package to an App Service web app or deployment slot in the connection's subscription.",
        Fields =
        [
            new() { Key = ResourceGroup, Label = "Resource group", Required = true, Lookup = true },
            new() { Key = App, Label = "App", Required = true, Lookup = true, DependsOn = [ResourceGroup] },
            new() { Key = Slot, Label = "Deployment slot", Lookup = true, DependsOn = [ResourceGroup, App], Help = "Leave blank for the production slot." },
            new() { Key = Timeout, Label = "Timeout (minutes)", Kind = FieldKind.Number, Default = "15", Help = "How long to wait for App Service to finish the deployment." },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config)
    {
        var slot = config.GetValueOrDefault(Slot);
        return string.IsNullOrWhiteSpace(slot) ? $"{config.GetValueOrDefault(App)}" : $"{config.GetValueOrDefault(App)} ({slot})";
    }

    public async Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, AzureAuthentication.ManagementScope, ct);
        var site = await FindSiteAsync(context, token, ct);
        return new ProviderTestResult(true, $"Signed in and found '{site.Name}' ({site.State}). Packages will be pushed to {site.ScmHost}.");
    }

    public async Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, AzureAuthentication.ManagementScope, ct);
        var site = await FindSiteAsync(context, token, ct);
        log($"Pushing the package to {site.ScmHost}.");

        var client = http.CreateClient(AzureModule.HttpClientName);
        Uri statusUrl;
        await using (var file = File.OpenRead(package.FilePath))
        {
            using var push = new HttpRequestMessage(HttpMethod.Post, $"https://{site.ScmHost}/api/zipdeploy?isAsync=true");
            push.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            push.Content = new StreamContent(file);
            push.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            using var accepted = await client.SendAsync(push, ct);
            if (!accepted.IsSuccessStatusCode)
                return new DeploymentOutcome(false, await DescribeAsync("App Service did not accept the package", accepted, ct));
            statusUrl = accepted.Headers.Location ?? new Uri($"https://{site.ScmHost}/api/deployments/latest");
        }

        // Kudu deployment status: 0 pending, 1 building, 2 deploying, 3 failed, 4 success.
        var deadline = DateTime.UtcNow.AddMinutes(int.TryParse(context.Get(Timeout), out var minutes) && minutes > 0 ? minutes : 15);
        string? lastProgress = null;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            using var poll = new HttpRequestMessage(HttpMethod.Get, statusUrl);
            poll.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(poll, ct);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Accepted)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                if (body.Length > 0)
                {
                    using var status = JsonDocument.Parse(body);
                    var root = status.RootElement;
                    var code = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : -1;
                    var progress = Text(root, "progress") ?? Text(root, "status_text");
                    if (!string.IsNullOrWhiteSpace(progress) && progress != lastProgress) log(lastProgress = progress);
                    if (code == 4) return new DeploymentOutcome(true, $"App Service reports the deployment succeeded (id {Text(root, "id")}).");
                    if (code == 3) return new DeploymentOutcome(false, $"App Service reports the deployment failed. {Text(root, "status_text")} Log: {Text(root, "log_url")}".Trim());
                }
            }
            else if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new DeploymentOutcome(false, await DescribeAsync("Lost access while waiting for the deployment", response, ct));
            }

            if (DateTime.UtcNow > deadline)
                return new DeploymentOutcome(false, "Timed out waiting for App Service to finish. The deployment may still complete; check the app's Deployment Center.");
        }
    }

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, AzureAuthentication.ManagementScope, ct);
        var subscription = $"/subscriptions/{Uri.EscapeDataString(context.Connection.Require(AzureHostingProvider.Subscription))}";
        string Group() => $"{subscription}/resourceGroups/{Uri.EscapeDataString(context.Require(ResourceGroup))}";

        switch (fieldKey)
        {
            case ResourceGroup:
            {
                // An identity is often granted access to individual apps only. It then cannot list resource
                // groups at all, so the groups of the apps it can see are offered as well.
                var options = new Dictionary<string, FieldOption>(StringComparer.OrdinalIgnoreCase);
                foreach (var apps in (await VisibleSitesAsync()).GroupBy(GroupOf, StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0))
                    options[apps.Key] = new FieldOption(apps.Key, apps.Key, "Contains " + string.Join(", ", apps.Select(Name).Order()));
                try
                {
                    foreach (var group in await AzureHostingProvider.ListAsync(http, token, $"{subscription}/resourcegroups?api-version=2021-04-01", ct))
                        options.TryAdd(Name(group), new FieldOption(Name(group), Name(group), AzureHostingProvider.Text(group, "location")));
                }
                catch (ProviderException) when (options.Count > 0)
                {
                    // Not allowed to list groups; the ones found through apps are what there is to offer.
                }
                return [.. options.Values.OrderBy(o => o.Label)];
            }
            case App:
            {
                var group = context.Require(ResourceGroup);
                var sites = new List<JsonElement>();
                try
                {
                    sites = await AzureHostingProvider.ListAsync(http, token, $"{Group()}/providers/Microsoft.Web/sites?api-version={ApiVersion}", ct);
                }
                catch (ProviderException)
                {
                    // No access at group level; fall through to the apps visible across the subscription.
                }
                if (sites.Count == 0)
                    sites = [.. (await VisibleSitesAsync()).Where(s => string.Equals(GroupOf(s), group, StringComparison.OrdinalIgnoreCase))];
                return [.. sites.Select(s => new FieldOption(Name(s), Name(s), Details(s))).OrderBy(o => o.Label)];
            }
            case Slot:
            {
                var slots = await AzureHostingProvider.ListAsync(http, token,
                    $"{Group()}/providers/Microsoft.Web/sites/{Uri.EscapeDataString(context.Require(App))}/slots?api-version={ApiVersion}", ct);
                // Slots are named "app/slot".
                return [.. slots.Select(s => Name(s)).Select(n => n[(n.LastIndexOf('/') + 1)..])
                    .Select(n => new FieldOption(n, n)).OrderBy(o => o.Label)];
            }
            default:
                return [];
        }

        // Every app in the subscription that this identity can read, whatever level its access was granted at.
        async Task<List<JsonElement>> VisibleSitesAsync()
        {
            try
            {
                return await AzureHostingProvider.ListAsync(http, token, $"{subscription}/providers/Microsoft.Web/sites?api-version={ApiVersion}", ct);
            }
            catch (ProviderException)
            {
                return [];
            }
        }

        // A resource id reads /subscriptions/{id}/resourceGroups/{group}/providers/...
        static string GroupOf(JsonElement resource)
        {
            var parts = (AzureHostingProvider.Text(resource, "id") ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
            var at = Array.FindIndex(parts, part => part.Equals("resourceGroups", StringComparison.OrdinalIgnoreCase));
            return at >= 0 && at + 1 < parts.Length ? parts[at + 1] : "";
        }

        static string Name(JsonElement resource) => AzureHostingProvider.Text(resource, "name") ?? "";

        static string Details(JsonElement site) => string.Join(" · ", new[]
        {
            AzureHostingProvider.Text(site, "properties", "defaultHostName"),
            AzureHostingProvider.Text(site, "properties", "state"),
            AzureHostingProvider.Text(site, "location"),
        }.Where(d => !string.IsNullOrEmpty(d)));
    }

    private sealed record Site(string Name, string State, string ScmHost);

    private async Task<Site> FindSiteAsync(DeploymentContext context, string token, CancellationToken ct)
    {
        var id = $"/subscriptions/{Uri.EscapeDataString(context.Connection.Require(AzureHostingProvider.Subscription))}/resourceGroups/{Uri.EscapeDataString(context.Require(ResourceGroup))}" +
                 $"/providers/Microsoft.Web/sites/{Uri.EscapeDataString(context.Require(App))}";
        if (context.Get(Slot) is { } slot) id += $"/slots/{Uri.EscapeDataString(slot)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{AzureHostingProvider.ArmUrl}{id}?api-version={ApiVersion}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.CreateClient(AzureModule.HttpClientName).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderException(response.StatusCode switch
            {
                HttpStatusCode.NotFound => "Azure has no such app in the connection's subscription. Check the resource group, app name and slot.",
                HttpStatusCode.Forbidden => "The credential signed in, but has no access to this app. Give it a role such as Website Contributor on the app.",
                _ => await DescribeAsync("Azure could not look up the app", response, ct),
            });
        }

        using var site = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var properties = site.RootElement.GetProperty("properties");
        string? scm = null;
        if (properties.TryGetProperty("hostNameSslStates", out var hosts) && hosts.ValueKind == JsonValueKind.Array)
        {
            scm = hosts.EnumerateArray().Where(h => Text(h, "hostType") == "Repository").Select(h => Text(h, "name")).FirstOrDefault();
        }
        return new Site(
            Text(site.RootElement, "name") ?? context.Require(App),
            Text(properties, "state") ?? "state unknown",
            scm ?? throw new ProviderException("Azure did not report a deployment (SCM) host for this app."));
    }

    private static async Task<string> DescribeAsync(string what, HttpResponseMessage response, CancellationToken ct)
    {
        var body = (await response.Content.ReadAsStringAsync(ct)).Trim();
        if (body.Length > 500) body = body[..500] + "…";
        return $"{what} ({(int)response.StatusCode} {response.ReasonPhrase}). {body}".Trim();
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
