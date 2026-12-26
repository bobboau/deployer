using Deployer.Core;
using Deployer.Shared;

namespace Deployer.Tests;

public class EngineTests
{
    private static readonly Guid Staging = Guid.NewGuid(), Production = Guid.NewGuid();
    private static readonly Guid ToStaging = Guid.NewGuid(), ToProduction = Guid.NewGuid();

    private static ProjectDto Project(Guid connectionId) => new()
    {
        Name = "Demo",
        SourceProviderKey = "fake-source",
        SourceConfig = new() { ["repository"] = "demo" },
        Environments =
        [
            new() { Id = Staging, Name = "Staging", HostingConnectionId = connectionId, TargetTypeKey = "fake-target", Config = new() { ["target"] = "stg" } },
            new() { Id = Production, Name = "Production", HostingConnectionId = connectionId, TargetTypeKey = "fake-target", Config = new() { ["target"] = "prod" } },
        ],
        Operations =
        [
            new()
            {
                Id = ToStaging,
                Name = "Deploy to staging",
                Steps =
                [
                    new() { Name = "builds", TypeKey = "source.list-builds" },
                    new() { Name = "build", TypeKey = "input.select", Config = new() { ["label"] = "Build", ["items"] = "${builds}" } },
                    new() { Name = "deploy", TypeKey = "deploy.artifact", Config = new() { ["environment"] = Staging.ToString(), ["item"] = "${build}" } },
                ],
            },
            new()
            {
                Id = ToProduction,
                Name = "Promote to production",
                Steps =
                [
                    new() { Name = "builds", TypeKey = "source.list-builds" },
                    new() { Name = "build", TypeKey = "input.select", Config = new() { ["label"] = "Build", ["items"] = "${builds}" } },
                    new() { Name = "gate", TypeKey = "deploy.require-deployed", Config = new() { ["environment"] = Staging.ToString(), ["item"] = "${build}" } },
                    new() { Name = "ok", TypeKey = "input.confirm", Config = new() { ["message"] = "Deploy ${build.label} to production?", ["button"] = "Publish ${build.label} to production" } },
                    new() { Name = "deploy", TypeKey = "deploy.artifact", Config = new() { ["environment"] = Production.ToString(), ["item"] = "${build}" } },
                ],
            },
        ],
    };

    private static async Task<TestApp> AppWithProject()
    {
        var app = new TestApp();
        var connection = await app.AddHostingConnection();
        await app.Use<ProjectService, ProjectDto>(p => p.CreateAsync(Project(connection.Id), default));
        return app;
    }

    [Fact]
    public async Task A_run_pauses_for_a_choice_then_deploys_what_was_chosen()
    {
        await using var app = await AppWithProject();

        var run = await app.Start(ToStaging);

        Assert.Equal(RunStatus.WaitingForInput, run.Status);
        Assert.Equal(InputKind.Select, run.PendingInput!.Kind);
        Assert.Equal(["build:101", "build:102"], run.PendingInput.Options.Select(o => o.Value));
        Assert.Null(run.PendingInput.SubmitLabel); // no button text configured: the UI says "Continue"
        Assert.Equal(StepStatus.WaitingForInput, run.Steps[1].Status);

        run = await app.Answer(run.Id, "build:102");

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal([("stg", "contents of artifact-102")], app.Target.Deployed);
        Assert.Equal("s3cret", app.Target.LastCredential!.Get("password"));
        Assert.Equal("acme", app.Target.LastAccount);
        Assert.Contains(run.Logs, l => l.Message == "fake deploying");
    }

    [Fact]
    public async Task A_merged_change_can_be_picked_and_deployed()
    {
        await using var app = new TestApp();
        app.Source.Merges.AddRange(
        [
            Merge("7", "main"), Merge("6", "legacy"), Merge("5", "main"),
        ]);
        var connection = await app.AddHostingConnection();
        var operation = Guid.NewGuid();
        await app.Use<ProjectService, ProjectDto>(p => p.CreateAsync(new ProjectDto
        {
            Name = "Merged",
            SourceProviderKey = "fake-source",
            SourceConfig = new() { ["repository"] = "demo" },
            Environments = [new() { Id = Staging, Name = "Server", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "srv" } }],
            Operations =
            [
                new()
                {
                    Id = operation,
                    Name = "Deploy a merged change",
                    Steps =
                    [
                        new() { Name = "merged", TypeKey = "source.list-merges", Config = new() { ["branch"] = "main" } },
                        new() { Name = "change", TypeKey = "input.select", Config = new() { ["label"] = "Merged change", ["items"] = "${merged}" } },
                        new() { Name = "deploy", TypeKey = "deploy.artifact", Config = new() { ["environment"] = Staging.ToString(), ["item"] = "${change}" } },
                    ],
                },
            ],
        }, default));

        var run = await app.Start(operation);
        Assert.Equal(["merge:7", "merge:5"], run.PendingInput!.Options.Select(o => o.Value)); // only what went into main

        run = await app.Answer(run.Id, "merge:5");
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal([("srv", "contents of code-after-5")], app.Target.Deployed);

        static Abstractions.SourceItem Merge(string number, string into) => new()
        {
            Kind = Abstractions.SourceItemKinds.Merge, Id = number, Label = $"#{number}: a change", Branch = into, CommitSha = $"c{number}",
            Artifacts = [new Abstractions.SourceArtifact($"code-after-{number}", "demo.tar.gz", "fake")],
        };
    }

    [Fact]
    public async Task One_environment_can_gate_another()
    {
        await using var app = await AppWithProject();

        var blocked = await app.Start(ToProduction);
        blocked = await app.Answer(blocked.Id, "build:101");
        Assert.Equal(RunStatus.Failed, blocked.Status);
        Assert.Contains("has not been deployed successfully to 'Staging'", blocked.Error);
        Assert.Empty(app.Target.Deployed);

        var staging = await app.Start(ToStaging);
        await app.Answer(staging.Id, "build:101");

        var promoted = await app.Start(ToProduction);
        promoted = await app.Answer(promoted.Id, "build:101");
        Assert.Equal(InputKind.Confirm, promoted.PendingInput!.Kind);
        Assert.Equal("Deploy Build 101 to production?", promoted.PendingInput.Message);
        Assert.Equal("Publish Build 101 to production", promoted.PendingInput.SubmitLabel);
        promoted = await app.Answer(promoted.Id, "yes");

        Assert.Equal(RunStatus.Succeeded, promoted.Status);
        Assert.Equal(["stg", "prod"], app.Target.Deployed.Select(d => d.Target));

        var status = await app.Use<ProjectService, List<EnvironmentStatusDto>>(async p =>
            await p.EnvironmentStatusAsync((await p.ListAsync(default))[0].Id, default));
        Assert.All(status, s => Assert.Equal("Build 101", s.CurrentLabel));
    }

    [Fact]
    public async Task A_failed_deployment_fails_the_run_and_does_not_open_the_gate()
    {
        await using var app = await AppWithProject();
        app.Target.Fail = true;

        var run = await app.Start(ToStaging);
        run = await app.Answer(run.Id, "build:101");

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("the target said no", run.Error);
        Assert.Equal(StepStatus.Failed, run.Steps[2].Status);

        app.Target.Fail = false;
        var promote = await app.Start(ToProduction);
        promote = await app.Answer(promote.Id, "build:101");
        Assert.Equal(RunStatus.Failed, promote.Status);
    }

    [Fact]
    public async Task A_waiting_run_can_be_cancelled()
    {
        await using var app = await AppWithProject();
        var run = await app.Start(ToStaging);

        run = await app.Use<Core.Engine.RunService, RunDto>(r => r.CancelAsync(run.Id, default));

        Assert.Equal(RunStatus.Cancelled, run.Status);
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Answer(run.Id, "build:101"));
    }

    [Fact]
    public async Task Saving_rejects_references_to_steps_that_do_not_come_earlier()
    {
        await using var app = new TestApp();
        var project = Project(Guid.Empty);
        project.Environments.Clear();
        project.Operations.RemoveAt(1);
        project.Operations[0].Steps.RemoveAt(2);
        project.Operations[0].Steps[1].Config["items"] = "${nothing}";

        var error = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<ProjectService, ProjectDto>(p => p.CreateAsync(project, default)));

        Assert.Contains(error.Errors, e => e.Contains("no earlier step is named 'nothing'"));
    }

    [Fact]
    public async Task An_environment_must_point_at_a_hosting_connection()
    {
        await using var app = new TestApp();
        var project = Project(Guid.NewGuid());
        project.Operations.Clear();

        var error = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<ProjectService, ProjectDto>(p => p.CreateAsync(project, default)));

        Assert.Contains(error.Errors, e => e.Contains("choose a hosting connection"));
    }

    [Fact]
    public async Task A_hosting_connection_is_configured_once_and_shared_by_environments()
    {
        await using var app = await AppWithProject();

        var connections = await app.Use<HostingConnectionService, List<HostingConnectionDto>>(h => h.ListAsync(default));
        var connection = Assert.Single(connections);
        Assert.Equal(2, connection.EnvironmentCount);

        // Changing the connection changes where every environment deploys, with no project edited.
        connection.Config["account"] = "globex";
        await app.Use<HostingConnectionService, HostingConnectionDto>(h => h.SaveAsync(connection.Id, connection, default));
        var run = await app.Start(ToStaging);
        await app.Answer(run.Id, "build:101");
        Assert.Equal("globex", app.Target.LastAccount);

        var inUse = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<HostingConnectionService, bool>(async h => { await h.DeleteAsync(connection.Id, default); return true; }));
        Assert.Contains("Demo", inUse.Message);
    }

    [Fact]
    public async Task A_hosting_connection_needs_the_credential_its_provider_requires()
    {
        await using var app = new TestApp();

        var error = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<HostingConnectionService, HostingConnectionDto>(h => h.SaveAsync(null, new HostingConnectionDto
            {
                Name = "No login", ProviderKey = "fake-host", Config = new() { ["account"] = "acme" },
            }, default)));

        Assert.Contains(error.Errors, e => e.Contains("needs a credential"));
    }

    [Fact]
    public async Task A_project_round_trips_and_can_be_edited()
    {
        await using var app = await AppWithProject();
        var saved = (await app.Use<ProjectService, ProjectDto>(async p => await p.GetAsync((await p.ListAsync(default))[0].Id, default)));
        Assert.Equal(["Staging", "Production"], saved.Environments.Select(e => e.Name));
        Assert.Equal(5, saved.Operations[1].Steps.Count);

        saved.Environments.Add(new EnvironmentDto
        {
            Id = Guid.NewGuid(), Name = "QA", HostingConnectionId = saved.Environments[0].HostingConnectionId,
            TargetTypeKey = "fake-target", Config = new() { ["target"] = "qa" },
        });
        saved.Operations.RemoveAt(1);
        var updated = await app.Use<ProjectService, ProjectDto>(p => p.UpdateAsync(saved.Id, saved, default));

        Assert.Equal(["Staging", "Production", "QA"], updated.Environments.Select(e => e.Name));
        Assert.Single(updated.Operations);
    }

    [Fact]
    public async Task Secrets_are_never_returned_and_a_blank_secret_keeps_the_stored_one()
    {
        await using var app = new TestApp();
        var created = await app.AddCredential();

        Assert.False(created.Values.ContainsKey("password"));
        Assert.Equal(["password"], created.SecretsSet);

        created.Name = "Renamed";
        await app.Use<CredentialService, CredentialDto>(c => c.SaveAsync(created.Id, created, default));
        var resolved = await app.Use<CredentialService, Abstractions.ResolvedCredential?>(c => c.ResolveAsync(created.Id, default));

        Assert.Equal("s3cret", resolved!.Get("password"));
        Assert.Equal("me", resolved.Get("account"));
    }
}
