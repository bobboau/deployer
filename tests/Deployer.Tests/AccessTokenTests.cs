using Deployer.Core;
using Deployer.Data;
using Deployer.Shared;

namespace Deployer.Tests;

public class AccessTokenTests
{
    private static Task<CreatedTokenDto> Create(TestApp app, UserDto owner, string[] scopes, string[]? creatorHolds = null, int? days = null) =>
        app.Use<ApiTokenService, CreatedTokenDto>(t => t.CreateAsync(
            new CreateTokenRequest { Name = "robot", Scopes = [.. scopes], ExpiresInDays = days }, owner.Id, creatorHolds ?? [ApiScopes.All], default));

    private static Task<TokenIdentity?> Validate(TestApp app, string secret) =>
        app.Use<ApiTokenService, TokenIdentity?>(t => t.ValidateAsync(secret, default));

    [Fact]
    public async Task A_token_validates_with_its_scopes_until_it_is_revoked()
    {
        await using var app = new TestApp();
        var admin = await app.AddUser("ada");
        var created = await Create(app, admin, [ApiScopes.ProjectsRead, ApiScopes.RunsRead]);

        var valid = await Validate(app, created.Secret);
        Assert.Equal("ada", valid!.UserName);
        Assert.Equal([ApiScopes.ProjectsRead, ApiScopes.RunsRead], valid.Scopes);
        Assert.False(ApiScopes.Grants(valid.Scopes, ApiScopes.RunsWrite));

        await app.Use<ApiTokenService, bool>(async t => { await t.RevokeAsync(created.Token.Id, admin.Id, default); return true; });
        Assert.Null(await Validate(app, created.Secret));
    }

    [Fact]
    public async Task Only_a_hash_of_the_secret_is_stored_and_wrong_secrets_fail()
    {
        await using var app = new TestApp();
        var created = await Create(app, await app.AddUser("ada"), [ApiScopes.All]);

        var stored = await app.Use<DeployerDbContext, ApiToken>(db => Task.FromResult(db.ApiTokens.Single()));
        Assert.DoesNotContain(created.Secret, stored.SecretHash + stored.Prefix + stored.Name);
        Assert.Null(await Validate(app, created.Secret + "x"));
        Assert.Null(await Validate(app, "not-a-token"));
    }

    [Fact]
    public async Task A_token_cannot_be_given_scopes_its_creator_lacks()
    {
        await using var app = new TestApp();
        var user = await app.AddUser("ada");

        var error = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            Create(app, user, [ApiScopes.RunsWrite], creatorHolds: [ApiScopes.TokensManage, ApiScopes.RunsRead]));
        Assert.Contains("do not hold it yourself", error.Message);
        await Assert.ThrowsAsync<ValidationFailedException>(() => Create(app, user, [ApiScopes.All], creatorHolds: [ApiScopes.TokensManage]));
        await Assert.ThrowsAsync<ValidationFailedException>(() => Create(app, user, ["made:up"]));
    }

    [Fact]
    public async Task A_token_can_be_renamed_and_its_limits_changed_without_a_new_secret()
    {
        await using var app = new TestApp();
        var admin = await app.AddUser("ada");
        var bob = await app.AddUser("bob");
        var created = await Create(app, admin, [ApiScopes.ProjectsRead, ApiScopes.RunsWrite]);
        Task<ApiTokenDto> Update(string[] scopes, string[] callerHolds, Guid? onlyIfOwnedBy = null, string name = "robot 2") =>
            app.Use<ApiTokenService, ApiTokenDto>(t => t.UpdateAsync(created.Token.Id,
                new UpdateTokenRequest { Name = name, Scopes = [.. scopes] }, onlyIfOwnedBy, callerHolds, default));

        // The same secret, other limits: one taken away, one added.
        var changed = await Update([ApiScopes.ProjectsRead, ApiScopes.HostingRead], [ApiScopes.All]);
        Assert.Equal("robot 2", changed.Name);
        Assert.Equal([ApiScopes.ProjectsRead, ApiScopes.HostingRead], (await Validate(app, created.Secret))!.Scopes);

        // Adding needs the caller to hold it; what the token already has may stay, and taking away is always allowed.
        var limited = new[] { ApiScopes.TokensManage };
        await Assert.ThrowsAsync<ValidationFailedException>(() => Update([ApiScopes.ProjectsRead, ApiScopes.HostingRead, ApiScopes.RunsWrite], limited));
        await Assert.ThrowsAsync<ValidationFailedException>(() => Update([ApiScopes.All], limited));
        Assert.Equal([ApiScopes.HostingRead], (await Update([ApiScopes.HostingRead], limited)).Scopes);
        await Assert.ThrowsAsync<ValidationFailedException>(() => Update([], [ApiScopes.All]));
        await Assert.ThrowsAsync<ValidationFailedException>(() => Update([ApiScopes.HostingRead], [ApiScopes.All], name: " "));

        // Someone else's token does not exist for those who do not manage users.
        await Assert.ThrowsAsync<NotFoundException>(() => Update([ApiScopes.HostingRead], [ApiScopes.All], onlyIfOwnedBy: bob.Id));

        // "Everything" replaces the list and follows the user's roles.
        Assert.Equal([ApiScopes.All], (await Update([ApiScopes.HostingRead, ApiScopes.All], [ApiScopes.All])).Scopes);

        // A revoked token stays as it was.
        await app.Use<ApiTokenService, bool>(async t => { await t.RevokeAsync(created.Token.Id, null, default); return true; });
        await Assert.ThrowsAsync<ValidationFailedException>(() => Update([ApiScopes.HostingRead], [ApiScopes.All]));
    }

    [Fact]
    public async Task A_token_never_does_more_than_its_user_can_right_now()
    {
        await using var app = new TestApp();
        await app.AddUser("admin");
        var operators = await app.AddRole("Operators", ApiScopes.ProjectsRead, ApiScopes.RunsWrite);
        var user = await app.AddUser("olga", roles: [operators.Id]);
        var everything = await Create(app, user, [ApiScopes.All]);
        var narrow = await Create(app, user, [ApiScopes.ProjectsRead, ApiScopes.CredentialsWrite]);

        Assert.Equal([ApiScopes.ProjectsRead, ApiScopes.RunsWrite], (await Validate(app, everything.Secret))!.Scopes);
        Assert.Equal([ApiScopes.ProjectsRead], (await Validate(app, narrow.Secret))!.Scopes);

        // Taking a permission out of the role takes it from the token at once.
        operators.Scopes = [ApiScopes.RunsWrite];
        await app.Use<RoleService, RoleDto>(r => r.SaveAsync(operators.Id, operators, default));
        Assert.Equal([ApiScopes.RunsWrite], (await Validate(app, everything.Secret))!.Scopes);
        Assert.Empty((await Validate(app, narrow.Secret))!.Scopes);

        // A disabled user's tokens stop working.
        user.IsDisabled = true;
        await app.Use<UserService, UserDto>(u => u.SaveAsync(user.Id, user, default));
        Assert.Null(await Validate(app, everything.Secret));
    }

    [Fact]
    public async Task Tokens_belong_to_users_and_others_cannot_touch_them()
    {
        await using var app = new TestApp();
        var ada = await app.AddUser("ada");
        var bob = await app.AddUser("bob");
        var adas = await Create(app, ada, [ApiScopes.All]);

        Assert.Single(await app.Use<ApiTokenService, List<ApiTokenDto>>(t => t.ListAsync(ada.Id, default)));
        Assert.Empty(await app.Use<ApiTokenService, List<ApiTokenDto>>(t => t.ListAsync(bob.Id, default)));
        Assert.Equal("ada", (await app.Use<ApiTokenService, List<ApiTokenDto>>(t => t.ListAsync(null, default))).Single().UserName);
        await Assert.ThrowsAsync<NotFoundException>(() =>
            app.Use<ApiTokenService, bool>(async t => { await t.RevokeAsync(adas.Token.Id, bob.Id, default); return true; }));

        // Making a token for someone else is for those who manage users.
        var forBob = new CreateTokenRequest { Name = "ci", Scopes = [ApiScopes.RunsRead], UserId = bob.Id };
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<ApiTokenService, CreatedTokenDto>(t => t.CreateAsync(forBob, ada.Id, [ApiScopes.TokensManage, ApiScopes.RunsRead], default)));
        var made = await app.Use<ApiTokenService, CreatedTokenDto>(t => t.CreateAsync(forBob, ada.Id, [ApiScopes.All], default));
        Assert.Equal("bob", (await Validate(app, made.Secret))!.UserName);
    }
}
