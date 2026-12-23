using System.Net.Http.Headers;
using Microsoft.JSInterop;

namespace Deployer.Client;

/// <summary>
/// The access token this browser uses for the API, kept in local storage. The UI is an API client like any
/// other: it has only the scopes of the token it was given (or full access where the server trusts localhost).
/// </summary>
public sealed class TokenStore(HttpClient http, IJSRuntime js)
{
    private const string Key = "deployer.token";

    /// <summary>True once the server has refused a request for lack of a valid token.</summary>
    public bool Required { get; private set; }
    public bool HasToken => http.DefaultRequestHeaders.Authorization is not null;
    public event Action? Changed;

    public async Task LoadAsync() => Apply(await js.InvokeAsync<string?>("localStorage.getItem", Key));

    public async Task SetAsync(string? token)
    {
        token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        if (token is null) await js.InvokeVoidAsync("localStorage.removeItem", Key);
        else await js.InvokeVoidAsync("localStorage.setItem", Key, token);
        Apply(token);
        Required = false;
        Changed?.Invoke();
    }

    public void MarkRequired()
    {
        if (Required) return;
        Required = true;
        Changed?.Invoke();
    }

    private void Apply(string? token) =>
        http.DefaultRequestHeaders.Authorization = string.IsNullOrEmpty(token) ? null : new AuthenticationHeaderValue("Bearer", token);
}
