using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Deployer.Core;
using Deployer.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Deployer.Server.Auth;

/// <summary>Requires the caller to hold a scope. Every API action carries exactly one of these.</summary>
public sealed class RequireScopeAttribute(string scope) : AuthorizeAttribute(ApiAuthentication.PolicyFor(scope));

public sealed class ApiAuthenticationOptions : AuthenticationSchemeOptions
{
    /// <summary>
    /// When true, requests from the server's own machine that carry no token get every scope. Meant for
    /// local development, where the browser UI then works without signing in. Leave it off when deployed:
    /// behind a reverse proxy every request can look local.
    /// </summary>
    public bool TrustLocalhost { get; set; }
}

/// <summary>
/// The API's only authentication: "Authorization: Bearer dpl_…" access tokens with scopes. The browser UI
/// uses the same mechanism as every other client; there is no separate, more privileged door.
/// </summary>
public sealed class ApiAuthentication(
    IOptionsMonitor<ApiAuthenticationOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiTokenService tokens)
    : AuthenticationHandler<ApiAuthenticationOptions>(options, logger, encoder)
{
    public const string Scheme = "AccessToken";
    public const string ScopeClaim = "scope";
    public const string LocalClaim = "local";

    public static string PolicyFor(string scope) => "scope:" + scope;

    public static IServiceCollection AddApiAuthentication(IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthentication(Scheme)
            .AddScheme<ApiAuthenticationOptions, ApiAuthentication>(Scheme, o =>
                o.TrustLocalhost = configuration.GetValue("Access:TrustLocalhost", false));
        services.AddAuthorization(authorization =>
        {
            foreach (var scope in ApiScopes.Known.Where(s => s.Key != ApiScopes.All))
            {
                authorization.AddPolicy(PolicyFor(scope.Key), policy => policy.RequireAssertion(context =>
                    ApiScopes.Grants(context.User.FindAll(ScopeClaim).Select(c => c.Value), scope.Key)));
            }
        });
        return services;
    }

    public static List<string> ScopesOf(ClaimsPrincipal user) => [.. user.FindAll(ScopeClaim).Select(c => c.Value)];

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = await tokens.ValidateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted);
            return token is null
                ? AuthenticateResult.Fail("The access token is unknown, revoked or expired.")
                : Success(token.Name, token.Scopes, local: false);
        }

        if (Options.TrustLocalhost && IsLocal()) return Success("local", [ApiScopes.All], local: true);
        return AuthenticateResult.NoResult();
    }

    private bool IsLocal() =>
        Context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address) &&
        !Request.Headers.ContainsKey("X-Forwarded-For") && !Request.Headers.ContainsKey("Forwarded");

    private static AuthenticateResult Success(string name, IEnumerable<string> scopes, bool local)
    {
        var claims = scopes.Select(s => new Claim(ScopeClaim, s)).Append(new Claim(ClaimTypes.Name, name));
        if (local) claims = claims.Append(new Claim(LocalClaim, "true"));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Response.WriteAsJsonAsync(new ErrorDto(["An access token is required: send 'Authorization: Bearer <token>'."]));
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Response.WriteAsJsonAsync(new ErrorDto(["This access token does not have the scope this action needs."]));
    }
}
