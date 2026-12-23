using Deployer.Core;
using Deployer.Shared;

namespace Deployer.Tests;

public class LookupTests
{
    [Fact]
    public async Task A_target_field_offers_named_choices_through_the_hosting_connection()
    {
        await using var app = new TestApp();
        var connection = await app.AddHostingConnection("acme");

        var result = await app.Use<LookupService, LookupResultDto>(l => l.TargetAsync(new LookupRequest
        {
            Key = "fake-target", Field = "target", HostingConnectionId = connection.Id, Values = new() { ["region"] = "eu" },
        }, default));

        Assert.True(result.Ok);
        Assert.Equal(new FieldOption("eu-1", "First app of acme", "eu"), Assert.Single(result.Options));
    }

    [Fact]
    public async Task A_lookup_that_cannot_run_explains_why_instead_of_failing()
    {
        await using var app = new TestApp();
        var connection = await app.AddHostingConnection();

        var missingDependency = await app.Use<LookupService, LookupResultDto>(l => l.TargetAsync(
            new LookupRequest { Key = "fake-target", Field = "target", HostingConnectionId = connection.Id }, default));
        Assert.False(missingDependency.Ok);
        Assert.Equal("Fill in Region first.", missingDependency.Message);

        var noConnection = await app.Use<LookupService, LookupResultDto>(l => l.TargetAsync(
            new LookupRequest { Key = "fake-target", Field = "target", Values = new() { ["region"] = "eu" } }, default));
        Assert.False(noConnection.Ok);
        Assert.Contains("hosting connection", noConnection.Message);

        var notALookup = await app.Use<LookupService, LookupResultDto>(l => l.TargetAsync(
            new LookupRequest { Key = "fake-target", Field = "region", HostingConnectionId = connection.Id }, default));
        Assert.False(notALookup.Ok);
    }

    [Fact]
    public async Task A_step_field_can_offer_choices_from_an_unsaved_source()
    {
        await using var app = new TestApp();

        var result = await app.Use<LookupService, LookupResultDto>(l => l.StepAsync(new LookupRequest
        {
            Key = "source.list-builds", Field = "branch",
            Source = new TestSourceRequest { ProviderKey = "fake-source", Config = new() { ["repository"] = "demo" } },
        }, default));

        Assert.Equal(["main", "release"], result.Options.Select(o => o.Value));
    }
}
