using System.Net.Http.Json;
using Deployer.Shared;

namespace Deployer.Client;

/// <summary>A failed API call, carrying messages fit to show to the user.</summary>
public sealed class ApiException(IReadOnlyList<string> errors) : Exception(string.Join(" ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// The server's API. The UI knows no provider, credential type or step type by name: it asks for the
/// catalog and renders what comes back. Keep it that way; see docs/ARCHITECTURE.md.
/// </summary>
public sealed class Api(HttpClient http, Session session)
{
    private CatalogDto? _catalog;

    public async Task<CatalogDto> CatalogAsync() => _catalog ??= await Get<CatalogDto>("api/catalog");

    public Task<List<ProjectSummaryDto>> ProjectsAsync() => Get<List<ProjectSummaryDto>>("api/projects");
    public Task<ProjectDto> ProjectAsync(Guid id) => Get<ProjectDto>($"api/projects/{id}");
    public Task<ProjectDto> CreateProjectAsync(ProjectDto project) => Send<ProjectDto>(HttpMethod.Post, "api/projects", project);
    public Task<ProjectDto> UpdateProjectAsync(ProjectDto project) => Send<ProjectDto>(HttpMethod.Put, $"api/projects/{project.Id}", project);
    public Task DeleteProjectAsync(Guid id) => Send(HttpMethod.Delete, $"api/projects/{id}");
    public Task<List<EnvironmentStatusDto>> EnvironmentStatusAsync(Guid id) => Get<List<EnvironmentStatusDto>>($"api/projects/{id}/environment-status");
    public Task<TestResultDto> TestSourceAsync(TestSourceRequest request) => Send<TestResultDto>(HttpMethod.Post, "api/projects/test-source", request);
    public Task<TestResultDto> TestEnvironmentAsync(TestEnvironmentRequest request) => Send<TestResultDto>(HttpMethod.Post, "api/projects/test-environment", request);

    public Task<List<HostingConnectionDto>> HostingConnectionsAsync() => Get<List<HostingConnectionDto>>("api/hosting-connections");
    public Task<HostingConnectionDto> SaveHostingConnectionAsync(HostingConnectionDto connection) => connection.Id == Guid.Empty
        ? Send<HostingConnectionDto>(HttpMethod.Post, "api/hosting-connections", connection)
        : Send<HostingConnectionDto>(HttpMethod.Put, $"api/hosting-connections/{connection.Id}", connection);
    public Task DeleteHostingConnectionAsync(Guid id) => Send(HttpMethod.Delete, $"api/hosting-connections/{id}");
    public Task<TestResultDto> TestHostingConnectionAsync(TestSourceRequest request) => Send<TestResultDto>(HttpMethod.Post, "api/hosting-connections/test", request);

    /// <param name="kind">What the field belongs to: source, hosting, target or step.</param>
    public Task<LookupResultDto> LookupAsync(string kind, LookupRequest request) => Send<LookupResultDto>(HttpMethod.Post, $"api/lookups/{kind}", request);

    public Task<List<CredentialDto>> CredentialsAsync() => Get<List<CredentialDto>>("api/credentials");
    public Task<CredentialDto> SaveCredentialAsync(CredentialDto credential) => credential.Id == Guid.Empty
        ? Send<CredentialDto>(HttpMethod.Post, "api/credentials", credential)
        : Send<CredentialDto>(HttpMethod.Put, $"api/credentials/{credential.Id}", credential);
    public Task DeleteCredentialAsync(Guid id) => Send(HttpMethod.Delete, $"api/credentials/{id}");

    public Task<RunDto> StartRunAsync(Guid operationId) => Send<RunDto>(HttpMethod.Post, $"api/operations/{operationId}/runs");
    public Task<ProjectDto> ApproveScheduleAsync(Guid operationId, string version) =>
        Send<ProjectDto>(HttpMethod.Post, $"api/operations/{operationId}/schedule/approve", new ApproveScheduleRequest { Version = version });
    public Task<ProjectDto> RejectScheduleAsync(Guid operationId) => Send<ProjectDto>(HttpMethod.Post, $"api/operations/{operationId}/schedule/reject");
    public Task<List<RunSummaryDto>> RunsAsync(Guid operationId) => Get<List<RunSummaryDto>>($"api/operations/{operationId}/runs");
    public Task<RunDto> RunAsync(Guid id) => Get<RunDto>($"api/runs/{id}");
    public Task<RunDto> SubmitInputAsync(Guid id, string value) => Send<RunDto>(HttpMethod.Post, $"api/runs/{id}/input", new SubmitInputRequest { Value = value });
    public Task<RunDto> CancelRunAsync(Guid id) => Send<RunDto>(HttpMethod.Post, $"api/runs/{id}/cancel");

    public Task<WhoAmIDto> MeAsync() => Get<WhoAmIDto>("api/me");
    public Task<SetupStateDto> SetupStateAsync() => Get<SetupStateDto>("api/setup");
    public Task<SessionDto> SetupAsync(SignInRequest request) => Send<SessionDto>(HttpMethod.Post, "api/setup", request);
    public Task<SessionDto> SignInAsync(SignInRequest request) => Send<SessionDto>(HttpMethod.Post, "api/session", request);
    public Task SignOutAsync() => Send(HttpMethod.Delete, "api/session");
    public Task ChangePasswordAsync(ChangePasswordRequest request) => Send(HttpMethod.Put, "api/me/password", request);

    public Task<List<ApiTokenDto>> TokensAsync(bool everyones = false) => Get<List<ApiTokenDto>>(everyones ? "api/tokens?all=true" : "api/tokens");
    public Task<CreatedTokenDto> CreateTokenAsync(CreateTokenRequest request) => Send<CreatedTokenDto>(HttpMethod.Post, "api/tokens", request);
    public Task<ApiTokenDto> UpdateTokenAsync(Guid id, UpdateTokenRequest request) => Send<ApiTokenDto>(HttpMethod.Put, $"api/tokens/{id}", request);
    public Task RevokeTokenAsync(Guid id) => Send(HttpMethod.Delete, $"api/tokens/{id}");

    public Task<List<UserDto>> UsersAsync() => Get<List<UserDto>>("api/users");
    public Task<UserDto> SaveUserAsync(UserDto user) => user.Id == Guid.Empty
        ? Send<UserDto>(HttpMethod.Post, "api/users", user)
        : Send<UserDto>(HttpMethod.Put, $"api/users/{user.Id}", user);
    public Task DeleteUserAsync(Guid id) => Send(HttpMethod.Delete, $"api/users/{id}");
    public Task<List<RoleDto>> RolesAsync() => Get<List<RoleDto>>("api/roles");
    public Task<RoleDto> SaveRoleAsync(RoleDto role) => role.Id == Guid.Empty
        ? Send<RoleDto>(HttpMethod.Post, "api/roles", role)
        : Send<RoleDto>(HttpMethod.Put, $"api/roles/{role.Id}", role);
    public Task DeleteRoleAsync(Guid id) => Send(HttpMethod.Delete, $"api/roles/{id}");

    private Task<T> Get<T>(string url) => Send<T>(HttpMethod.Get, url);

    private async Task<T> Send<T>(HttpMethod method, string url, object? body = null)
    {
        using var response = await SendCore(method, url, body);
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new ApiException(["The server sent an empty answer."]);
    }

    private async Task Send(HttpMethod method, string url, object? body = null)
    {
        using var response = await SendCore(method, url, body);
    }

    private async Task<HttpResponseMessage> SendCore(HttpMethod method, string url, object? body)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request);
        }
        catch (HttpRequestException)
        {
            throw new ApiException(["The server could not be reached."]);
        }
        if (response.IsSuccessStatusCode) return response;
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) session.MarkSignInRequired();

        using (response)
        {
            ErrorDto? error = null;
            try { error = await response.Content.ReadFromJsonAsync<ErrorDto>(); }
            catch (Exception) { /* not our error shape */ }
            throw new ApiException(error?.Errors is { Count: > 0 } errors
                ? errors
                : [$"The server answered {(int)response.StatusCode} {response.ReasonPhrase}."]);
        }
    }
}
