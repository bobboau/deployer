using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Providers.Azure;

/// <summary>
/// The blobs of a storage account, as files that can be listed and downloaded. Nothing is deployed to it and
/// nothing is written or deleted there: the identity needs only "Storage Blob Data Reader" on the account.
/// </summary>
public sealed class AzureStorageProvider(IHttpClientFactory http) : IDeploymentProvider, IFileSourceProvider
{
    public const string Key = "azure-storage-account";
    private const string Account = "account", Containers = "containers";
    private const string StorageScope = "https://storage.azure.com/.default";
    private const string ApiVersion = "2021-08-06";

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Storage account (blobs)",
        HostingProviderKey = AzureHostingProvider.Key,
        Description = "The blob containers of a storage account. Its files can be downloaded; nothing is deployed to it. "
                      + "The connection's identity needs the role Storage Blob Data Reader on the account.",
        Fields =
        [
            new()
            {
                Key = Account, Label = "Storage account", Required = true, Lookup = true,
                Help = "Listed when the identity may see the subscription's storage accounts; otherwise type the name.",
            },
            new()
            {
                Key = Containers, Label = "Containers", Placeholder = "avatars, uploads",
                Help = "Which containers, separated by commas. Leave blank for all of them (system containers, whose names start with $, are left out).",
            },
        ],
    };

    public string TargetTypeKey => Key;

    public string Summarize(IReadOnlyDictionary<string, string?> target) =>
        string.IsNullOrWhiteSpace(target.GetValueOrDefault(Containers)) ? $"{target.GetValueOrDefault(Account)}" : $"{target.GetValueOrDefault(Account)} ({target.GetValueOrDefault(Containers)})";

    public Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct) =>
        Task.FromResult(new DeploymentOutcome(false, "A storage account is not something a build can be deployed to."));

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct)
    {
        if (fieldKey != Account) return [];
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, AzureAuthentication.ManagementScope, ct);
        var subscription = Uri.EscapeDataString(context.Connection.Require(AzureHostingProvider.Subscription));
        var accounts = await AzureHostingProvider.ListAsync(http, token,
            $"/subscriptions/{subscription}/providers/Microsoft.Storage/storageAccounts?api-version=2023-01-01", ct);
        return [.. accounts
            .Select(a => new FieldOption(AzureHostingProvider.Text(a, "name") ?? "", AzureHostingProvider.Text(a, "name") ?? "", AzureHostingProvider.Text(a, "location")))
            .Where(o => o.Value.Length > 0).OrderBy(o => o.Label)];
    }

    public async Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, StorageScope, ct);
        var containers = await ContainersAsync(context, token, ct);
        return new ProviderTestResult(true, $"Signed in to '{context.Require(Account)}'. Containers: {string.Join(", ", containers)}.");
    }

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(DeploymentContext context, Action<string> log, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, StorageScope, ct);
        var files = new List<RemoteFile>();
        foreach (var container in await ContainersAsync(context, token, ct))
        {
            var before = files.Count;
            string? marker = null;
            do
            {
                var page = await GetXmlAsync(context, token,
                    $"{Uri.EscapeDataString(container)}?restype=container&comp=list&maxresults=5000" + (marker is null ? "" : "&marker=" + Uri.EscapeDataString(marker)), ct);
                foreach (var blob in page.Descendants("Blob"))
                {
                    var name = blob.Element("Name")?.Value;
                    var properties = blob.Element("Properties");
                    if (string.IsNullOrEmpty(name) || properties is null) continue;
                    long.TryParse(properties.Element("Content-Length")?.Value, out var size);
                    DateTime? modified = DateTime.TryParse(properties.Element("Last-Modified")?.Value, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when) ? when : null;
                    files.Add(new RemoteFile($"{container}/{name}", size, modified));
                }
                marker = page.Root?.Element("NextMarker")?.Value is { Length: > 0 } next ? next : null;
            } while (marker is not null);
            log($"Container '{container}': {files.Count - before} files.");
        }
        return files;
    }

    public async Task<Stream> OpenFileAsync(DeploymentContext context, RemoteFile file, CancellationToken ct)
    {
        var token = await AzureAuthentication.GetTokenAsync(context.Connection.Credential, StorageScope, ct);
        var path = string.Join('/', file.Path.Split('/').Select(Uri.EscapeDataString));
        var response = await SendAsync(context, token, path, ct);
        return await response.Content.ReadAsStreamAsync(ct);
    }

    /// <summary>The containers to read: those named in the settings, or all but the system ones.</summary>
    private async Task<List<string>> ContainersAsync(DeploymentContext context, string token, CancellationToken ct)
    {
        var all = new List<string>();
        string? marker = null;
        do
        {
            var page = await GetXmlAsync(context, token, "?comp=list" + (marker is null ? "" : "&marker=" + Uri.EscapeDataString(marker)), ct);
            all.AddRange(page.Descendants("Container").Select(c => c.Element("Name")?.Value ?? "").Where(n => n.Length > 0));
            marker = page.Root?.Element("NextMarker")?.Value is { Length: > 0 } next ? next : null;
        } while (marker is not null);

        var wanted = (context.Get(Containers) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (wanted.Length == 0) return [.. all.Where(n => !n.StartsWith('$')).Order(StringComparer.Ordinal)];
        var missing = wanted.Where(w => !all.Contains(w, StringComparer.Ordinal)).ToList();
        return missing.Count > 0
            ? throw new ProviderException($"The storage account has no container named {string.Join(", ", missing.Select(m => $"'{m}'"))}. It has: {string.Join(", ", all)}.")
            : [.. wanted];
    }

    private async Task<XDocument> GetXmlAsync(DeploymentContext context, string token, string pathAndQuery, CancellationToken ct)
    {
        using var response = await SendAsync(context, token, pathAndQuery, ct);
        return XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<HttpResponseMessage> SendAsync(DeploymentContext context, string token, string pathAndQuery, CancellationToken ct)
    {
        var account = context.Require(Account);
        if (!account.All(c => char.IsAsciiLetterOrDigit(c))) throw new ProviderException($"'{account}' is not a storage account name (letters and digits only).");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{account}.blob.core.windows.net/{pathAndQuery}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("x-ms-version", ApiVersion);
        HttpResponseMessage response;
        try
        {
            response = await http.CreateClient(AzureModule.HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"Could not reach storage account '{account}': {ex.Message}", ex);
        }
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new ProviderException(status switch
        {
            HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized =>
                $"Signed in, but this identity may not read the blobs of '{account}'. Give it the role Storage Blob Data Reader on the storage account (it can take a few minutes to apply).",
            HttpStatusCode.NotFound => $"Storage account '{account}' has nothing at that address.",
            _ => $"Storage account '{account}' answered {(int)status}.",
        });
    }
}
