using Deployer.Core;
using Deployer.Shared;

namespace Deployer.Tests;

public class AccessTokenTests
{
    private static Task<CreatedTokenDto> Create(TestApp app, string[] scopes, string[]? creatorHolds = null, int? days = null) =>
        app.Use<ApiTokenService, CreatedTokenDto>(t => t.CreateAsync(
            new CreateTokenRequest { Name = "robot", Scopes = [.. scopes], ExpiresInDays = days }, creatorHolds ?? [ApiScopes.All], default));

    [Fact]
    public async Task A_token_validates_with_its_scopes_until_it_is_revoked()
    {
        await using var app = new TestApp();
        var created = await Create(app, [ApiScopes.ProjectsRead, ApiScopes.RunsRead]);

        var valid = await app.Use<ApiTokenService, ApiTokenDto?>(t => t.ValidateAsync(created.Secret, default));
        Assert.Equal([ApiScopes.ProjectsRead, ApiScopes.RunsRead], valid!.Scopes);
        Assert.True(ApiScopes.Grants(valid.Scopes, ApiScopes.RunsRead));
        Assert.False(ApiScopes.Grants(valid.Scopes, ApiScopes.RunsWrite));

        await app.Use<ApiTokenService, bool>(async t => { await t.RevokeAsync(created.Token.Id, default); return true; });
        Assert.Null(await app.Use<ApiTokenService, ApiTokenDto?>(t => t.ValidateAsync(created.Secret, default)));
    }

    [Fact]
    public async Task Only_a_hash_of_the_secret_is_stored_and_wrong_secrets_fail()
    {
        await using var app = new TestApp();
        var created = await Create(app, [ApiScopes.All]);

        var stored = await app.Use<Data.DeployerDbContext, Data.ApiToken>(db => Task.FromResult(db.ApiTokens.Single()));
        Assert.DoesNotContain(created.Secret, stored.SecretHash + stored.Prefix + stored.Name);
        Assert.Null(await app.Use<ApiTokenService, ApiTokenDto?>(t => t.ValidateAsync(created.Secret + "x", default)));
        Assert.Null(await app.Use<ApiTokenService, ApiTokenDto?>(t => t.ValidateAsync("not-a-token", default)));
    }

    [Fact]
    public async Task A_token_cannot_be_given_scopes_its_creator_lacks()
    {
        await using var app = new TestApp();

        var error = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            Create(app, [ApiScopes.RunsWrite], creatorHolds: [ApiScopes.TokensManage, ApiScopes.RunsRead]));
        Assert.Contains("do not hold it yourself", error.Message);
        await Assert.ThrowsAsync<ValidationFailedException>(() => Create(app, [ApiScopes.All], creatorHolds: [ApiScopes.TokensManage]));
        await Assert.ThrowsAsync<ValidationFailedException>(() => Create(app, ["made:up"]));
    }
}
