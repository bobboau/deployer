using Deployer.Core;
using Deployer.Data;
using Deployer.Shared;

namespace Deployer.Tests;

public class UserTests
{
    private static Task<SessionDto?> SignIn(TestApp app, string name, string password) =>
        app.Use<UserService, SessionDto?>(u => u.SignInAsync(new SignInRequest { UserName = name, Password = password }, default));

    private static Task<TokenIdentity?> Validate(TestApp app, string secret) =>
        app.Use<ApiTokenService, TokenIdentity?>(t => t.ValidateAsync(secret, default));

    [Fact]
    public async Task The_first_user_is_set_up_as_an_administrator_and_only_once()
    {
        await using var app = new TestApp();
        Assert.True(await app.Use<UserService, bool>(u => u.SetupRequiredAsync(default)));

        var session = await app.Use<UserService, SessionDto>(u => u.SetupAsync(new SignInRequest { UserName = "ada", Password = "x" }, default));
        var identity = await Validate(app, session.Token);
        Assert.Equal(["Administrator"], identity!.Roles);
        Assert.Equal([ApiScopes.All], identity.Scopes);
        Assert.True(identity.IsSession);

        Assert.False(await app.Use<UserService, bool>(u => u.SetupRequiredAsync(default)));
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<UserService, SessionDto>(u => u.SetupAsync(new SignInRequest { UserName = "eve", Password = "x" }, default)));
    }

    [Fact]
    public async Task Signing_in_needs_the_right_password_and_an_enabled_account()
    {
        await using var app = new TestApp();
        var user = await app.AddUser("Ada", password: "1"); // any password is accepted: there are no rules

        Assert.NotNull(await SignIn(app, "ada", "1")); // user names ignore case
        Assert.Null(await SignIn(app, "ada", "2"));
        Assert.Null(await SignIn(app, "nobody", "1"));

        var stored = await app.Use<DeployerDbContext, User>(db => Task.FromResult(db.Users.Single()));
        Assert.DoesNotContain("1$", stored.PasswordHash[^3..]);
        Assert.StartsWith("pbkdf2-sha256$", stored.PasswordHash);

        await app.AddUser("second"); // so that disabling Ada leaves an administrator
        user.IsDisabled = true;
        await app.Use<UserService, UserDto>(u => u.SaveAsync(user.Id, user, default));
        Assert.Null(await SignIn(app, "ada", "1"));
    }

    [Fact]
    public async Task A_users_permissions_are_those_of_their_roles()
    {
        await using var app = new TestApp();
        await app.AddUser("admin");
        var readers = await app.AddRole("Readers", ApiScopes.ProjectsRead, ApiScopes.RunsRead);
        var deployers = await app.AddRole("Deployers", ApiScopes.RunsWrite);
        await app.AddUser("rita", roles: [readers.Id, deployers.Id]);
        await app.AddUser("noel", roles: []);

        var rita = await Validate(app, (await SignIn(app, "rita", "pw"))!.Token);
        Assert.Equal(["Deployers", "Readers"], rita!.Roles);
        Assert.Equal([ApiScopes.ProjectsRead, ApiScopes.RunsRead, ApiScopes.RunsWrite], rita.Scopes.Order());
        Assert.Empty((await Validate(app, (await SignIn(app, "noel", "pw"))!.Token))!.Scopes);

        await Assert.ThrowsAsync<ValidationFailedException>(() => app.AddRole("Bad", "made:up"));
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.AddRole("readers", ApiScopes.RunsRead));
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.AddUser("RITA"));
    }

    [Fact]
    public async Task Changing_a_password_ends_the_users_other_sessions()
    {
        await using var app = new TestApp();
        var user = await app.AddUser("ada", password: "old");
        var here = await SignIn(app, "ada", "old");
        var elsewhere = await SignIn(app, "ada", "old");
        var hereId = (await Validate(app, here!.Token))!.TokenId;

        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Use<UserService, bool>(async u =>
        {
            await u.ChangePasswordAsync(user.Id, new ChangePasswordRequest { CurrentPassword = "wrong", NewPassword = "new" }, hereId, default);
            return true;
        }));
        await app.Use<UserService, bool>(async u =>
        {
            await u.ChangePasswordAsync(user.Id, new ChangePasswordRequest { CurrentPassword = "old", NewPassword = "new" }, hereId, default);
            return true;
        });

        Assert.NotNull(await Validate(app, here.Token));
        Assert.Null(await Validate(app, elsewhere!.Token));
        Assert.Null(await SignIn(app, "ada", "old"));
        Assert.NotNull(await SignIn(app, "ada", "new"));
    }

    [Fact]
    public async Task There_is_always_someone_who_can_administer()
    {
        await using var app = new TestApp();
        var admin = await app.AddUser("ada");
        var other = await app.AddUser("bob", roles: []);

        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Use<UserService, bool>(async u => { await u.DeleteAsync(admin.Id, default); return true; }));
        admin.IsDisabled = true;
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Use<UserService, UserDto>(u => u.SaveAsync(admin.Id, admin, default)));
        admin.IsDisabled = false;
        admin.RoleIds = [];
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Use<UserService, UserDto>(u => u.SaveAsync(admin.Id, admin, default)));
        Assert.Equal([Role.AdministratorId], (await app.Use<UserService, List<UserDto>>(u => u.ListAsync(default))).Single(u => u.UserName == "ada").RoleIds);

        // The built-in role cannot be changed or deleted; a role in use cannot be deleted.
        var roles = await app.Use<RoleService, List<RoleDto>>(r => r.ListAsync(default));
        var builtIn = roles.Single();
        Assert.True(builtIn.IsBuiltIn);
        builtIn.Scopes = [];
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Use<RoleService, RoleDto>(r => r.SaveAsync(builtIn.Id, builtIn, default)));
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Use<RoleService, bool>(async r => { await r.DeleteAsync(builtIn.Id, default); return true; }));

        // Once someone else is an administrator, the first one can go.
        other.RoleIds = [Role.AdministratorId];
        await app.Use<UserService, UserDto>(u => u.SaveAsync(other.Id, other, default));
        await app.Use<UserService, bool>(async u => { await u.DeleteAsync(admin.Id, default); return true; });
    }
}
