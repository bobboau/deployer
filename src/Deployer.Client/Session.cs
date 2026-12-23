using System.Net.Http.Headers;
using Deployer.Shared;
using Microsoft.JSInterop;

namespace Deployer.Client;

/// <summary>
/// Who is using this browser. Signing in gives the browser a session token, kept in local storage and sent
/// with every API call. The UI is an API client like any other: it can do what that user may do, no more.
/// </summary>
public sealed class Session(HttpClient http, IJSRuntime js)
{
    private const string Key = "deployer.session";

    /// <summary>True once the server has refused a request because nobody is signed in.</summary>
    public bool SignInRequired { get; private set; }
    /// <summary>The signed-in user and their permissions; null until the server has said.</summary>
    public WhoAmIDto? Me { get; private set; }
    public event Action? Changed;

    /// <summary>Whether to show something that needs a permission. Unknown yet counts as no.</summary>
    public bool Can(string scope) => Me is not null && ApiScopes.Grants(Me.Scopes, scope);

    public async Task LoadAsync() => Apply(await js.InvokeAsync<string?>("localStorage.getItem", Key));

    public async Task SetTokenAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) await js.InvokeVoidAsync("localStorage.removeItem", Key);
        else await js.InvokeVoidAsync("localStorage.setItem", Key, token);
        Apply(token);
    }

    public void SetMe(WhoAmIDto me)
    {
        Me = me;
        SignInRequired = false;
        Changed?.Invoke();
    }

    public void MarkSignInRequired()
    {
        if (SignInRequired) return;
        SignInRequired = true;
        Me = null;
        Changed?.Invoke();
    }

    private void Apply(string? token) =>
        http.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(token) ? null : new AuthenticationHeaderValue("Bearer", token.Trim());
}
