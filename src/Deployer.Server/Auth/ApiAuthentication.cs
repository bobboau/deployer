using System.Security.Claims;
using System.Text.Encodings.Web;
using Deployer.Core;
using Deployer.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Deployer.Server.Auth;

/// <summary>Requires the caller to hold a permission. Every API action carries exactly one of these.</summary>
public sealed class RequireScopeAttribute(string scope) : AuthorizeAttribute(ApiAuthentication.PolicyFor(scope));

/// <summary>
/// The API's only authentication: "Authorization: Bearer dpl_…". The token is either the session a user got
/// by signing in with a password, or an access token a user made for a program; both act as that user, with
/// that user's permissions at most. The browser UI uses the same mechanism as every other client; there is
/// no separate, more privileged door, and nothing but signing in works without a user: no trusted
/// addresses, no development bypass.
/// </summary>
public sealed class ApiAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiTokenService tokens)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Scheme = "AccessToken";
    public const string ScopeClaim = "scope";
    public const string TokenClaim = "token";
    public const string SessionClaim = "session";
    public const string DisplayNameClaim = "display";

    public static string PolicyFor(string scope) => "scope:" + scope;

    public static IServiceCollection AddApiAuthentication(IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthentication(Scheme)
            .AddScheme<AuthenticationSchemeOptions, ApiAuthentication>(Scheme, _ => { });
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

    /// <summary>The user the caller is signed in as. Every authenticated caller is one.</summary>
    public static Guid? UserIdOf(ClaimsPrincipal user) => Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static Guid? TokenIdOf(ClaimsPrincipal user) => Guid.TryParse(user.FindFirstValue(TokenClaim), out var id) ? id : null;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var identity = await tokens.ValidateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted);
            if (identity is null) return AuthenticateResult.Fail("The sign-in or access token is unknown, revoked or expired.");
            return Success(identity.UserName, identity.Scopes,
            [
                new Claim(ClaimTypes.NameIdentifier, identity.UserId.ToString()),
                new Claim(TokenClaim, identity.TokenId.ToString()),
                new Claim(SessionClaim, identity.IsSession ? "true" : "false"),
                new Claim(DisplayNameClaim, identity.DisplayName),
                .. identity.Roles.Select(r => new Claim(ClaimTypes.Role, r)),
            ]);
        }

        return AuthenticateResult.NoResult();
    }

    private static AuthenticateResult Success(string name, IEnumerable<string> scopes, IEnumerable<Claim> more)
    {
        var claims = scopes.Select(s => new Claim(ScopeClaim, s)).Append(new Claim(ClaimTypes.Name, name)).Concat(more);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Response.WriteAsJsonAsync(new ErrorDto(["Sign in first (POST /api/session), or send an access token: 'Authorization: Bearer <token>'."]));
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Response.WriteAsJsonAsync(new ErrorDto(["You do not have the permission this action needs."]));
    }
}
