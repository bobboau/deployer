using Deployer.Abstractions;
using Deployer.Core;
using Deployer.Core.Engine;
using Deployer.Shared;

namespace Deployer.Tests;

public class ApprovalTests
{
    private static readonly Editor Eddie = new("eddie", MayRun: false);
    private static readonly Editor Rita = new("rita", MayRun: true);

    private static Task<ProjectDto> SaveAs(TestApp app, Editor who, ProjectDto dto, Guid? id) =>
        app.Use<ProjectService, ProjectDto>(p => id is { } existing ? p.UpdateAsync(existing, dto, default, who) : p.CreateAsync(dto, default, who));

    private static Task<ProjectDto> Approve(TestApp app, ProjectDto project, string? version = null) =>
        app.Use<ProjectService, ProjectDto>(p => p.ApproveAsync(project.Id, version ?? project.Approval!.Version!, "rita", default));

    private static Task<ProjectDto> Reject(TestApp app, ProjectDto project) =>
        app.Use<ProjectService, ProjectDto>(p => p.RejectAsync(project.Id, default));

    private static Task<ProjectDto> Get(TestApp app, Guid id) => app.Use<ProjectService, ProjectDto>(p => p.GetAsync(id, default));

    private sealed record Demo(ProjectDto Project, HostingConnectionDto Connection, Guid Staging, Guid Production, Guid Nightly, Guid ByHand);

    private static async Task<Demo> Create(TestApp app, Editor who)
    {
        var connection = await app.AddHostingConnection();
        Guid staging = Guid.NewGuid(), production = Guid.NewGuid(), nightly = Guid.NewGuid(), byHand = Guid.NewGuid();
        var project = new ProjectDto
        {
            Name = "Demo", SourceProviderKey = "fake-source", SourceConfig = new() { ["repository"] = "demo" },
            Environments =
            [
                new() { Id = staging, Name = "Staging", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "stg" } },
                new() { Id = production, Name = "Production", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "prod" } },
            ],
            Operations =
            [
                new()
                {
                    Id = nightly, Name = "Nightly", Schedule = new() { Kind = ScheduleKind.Daily, Time = "01:00" },
                    Steps =
                    [
                        new() { Name = "builds", TypeKey = "source.list-builds", Config = new() { ["limit"] = "5" } },
                        new() { Name = "deploy", TypeKey = "deploy.artifact", Config = new() { ["environment"] = staging.ToString(), ["item"] = "${builds}" } },
                    ],
                },
                new() { Id = byHand, Name = "By hand", Steps = [new() { Name = "tags", TypeKey = "source.list-tags" }] },
            ],
        };
        return new Demo(await SaveAs(app, who, project, null), connection, staging, production, nightly, byHand);
    }

    [Fact]
    public async Task What_someone_who_may_not_run_changes_waits_and_locks_the_project()
    {
        await using var app = new TestApp();
        var demo = await Create(app, Rita);
        var saved = demo.Project;

        // Saved by someone who may run: approved by that.
        Assert.False(saved.Approval!.Pending);
        Assert.Equal("rita", saved.Approval.ApprovedBy);
        Assert.All(saved.Operations, o => Assert.False(o.Waiting));
        Assert.NotNull(saved.Operations[0].Schedule!.NextRunAt);

        // Notes and descriptions decide nothing about a run: nothing waits.
        saved.Operations[0].Notes = "Checked on Mondays.";
        saved.Description = "A demonstration.";
        saved = await SaveAs(app, Eddie, saved, saved.Id);
        Assert.False(saved.Approval!.Pending);

        // A step changes: the project waits, the operation it touches cannot start, the other one still can.
        saved.Operations[1].Steps[0].Config["limit"] = "2";
        saved = await SaveAs(app, Eddie, saved, saved.Id);
        Assert.True(saved.Approval!.Pending);
        Assert.True(saved.Approval.CanReject);
        Assert.Equal("eddie", saved.Approval.ChangedBy);
        Assert.Equal(["Operation 'By hand', step 'tags': 'Maximum items' was set to '2'."], saved.Approval.Changes);
        Assert.False(saved.Operations[0].Waiting);
        Assert.NotNull(saved.Operations[0].Schedule!.NextRunAt);
        Assert.True(saved.Operations[1].Waiting);
        Assert.Contains("waits for approval", (await Assert.ThrowsAsync<ValidationFailedException>(() => app.Start(demo.ByHand))).Message);

        // While it waits nothing more can be edited, by anyone, not even back to what it was or only the notes.
        saved.Operations[1].Steps[0].Config.Remove("limit");
        foreach (var who in new[] { Eddie, Rita })
            Assert.Contains("approved or rejected", (await Assert.ThrowsAsync<ValidationFailedException>(() => SaveAs(app, who, saved, saved.Id))).Message);
        // Nor the hosting connection it deploys through.
        var connection = demo.Connection;
        connection.Config["account"] = "other";
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<HostingConnectionService, HostingConnectionDto>(h => h.SaveAsync(connection.Id, connection, default, Rita)));

        // Rejecting puts back what was approved, and the project is open again.
        saved = await Reject(app, saved);
        Assert.False(saved.Approval!.Pending);
        Assert.False(saved.Operations[1].Steps[0].Config.ContainsKey("limit"));
        Assert.Equal("Checked on Mondays.", saved.Operations[0].Notes);
        await app.Start(demo.ByHand);

        // Several changes at once: the summary names each, and environments belong to every operation.
        var nightly = saved.Operations[0];
        nightly.Name = "Every night";
        nightly.Schedule!.Time = "03:30";
        nightly.Steps[1].Config["environment"] = demo.Production.ToString();
        nightly.Steps[0].Config.Remove("limit");
        nightly.Steps.Insert(1, new() { Name = "tags", TypeKey = "source.list-tags" });
        saved.Environments[1].Config["target"] = "elsewhere";
        saved.Environments.Add(new() { Id = Guid.NewGuid(), Name = "Extra", HostingConnectionId = demo.Connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "x" } });
        saved.Operations.Add(new() { Id = Guid.NewGuid(), Name = "New one", Steps = [new() { Name = "tags", TypeKey = "source.list-tags" }] });
        saved = await SaveAs(app, Eddie, saved, saved.Id);
        Assert.Equal(
        [
            "Environment 'Extra' was added: Fake target through the hosting connection 'Fake host (acme)' (Target 'x').",
            "Environment 'Production': 'Target' changed from 'prod' to 'elsewhere'.",
            "Operation 'Nightly' was renamed to 'Every night'.",
            "Operation 'Every night': schedule changed from every day at 01:00 to every day at 03:30.",
            "Operation 'Every night', step 'builds': 'Maximum items' was cleared (it was '5').",
            "Operation 'Every night': step 'tags' was added, Fetch tags.",
            "Operation 'Every night', step 'deploy': 'Environment' changed from 'Staging' to 'Production'.",
            "Operation 'New one' was added: no schedule, it runs only when someone starts it.",
            "Operation 'New one', step 1 'tags': Fetch tags.",
        ], saved.Approval!.Changes);
        Assert.All(saved.Operations, o => Assert.True(o.Waiting));
        Assert.Null(saved.Operations[0].Schedule!.NextRunAt);
        Assert.Empty(await app.Use<Scheduler, List<Guid>>(s => s.StartDueAsync(DateTime.UtcNow.AddDays(2), TimeZoneInfo.Utc, default)));

        // Rejecting undoes all of it, including what was added.
        saved = await Reject(app, saved);
        Assert.Equal(["Nightly", "By hand"], saved.Operations.Select(o => o.Name));
        Assert.Equal(["Staging", "Production"], saved.Environments.Select(e => e.Name));
        Assert.Equal("prod", saved.Environments[1].Config["target"]);
        Assert.Equal("01:00", saved.Operations[0].Schedule!.Time);
        Assert.Equal(["builds", "deploy"], saved.Operations[0].Steps.Select(s => s.Name));
        Assert.Equal(demo.Staging.ToString(), saved.Operations[0].Steps[1].Config["environment"]);
        Assert.NotNull(saved.Operations[0].Schedule!.NextRunAt);

        // Approving keeps the change; it names what was looked at.
        saved.Operations[0].Schedule!.Time = "04:00";
        saved = await SaveAs(app, Eddie, saved, saved.Id);
        await Assert.ThrowsAsync<ValidationFailedException>(() => Approve(app, saved, "0000000000000000"));
        saved = await Approve(app, saved);
        Assert.False(saved.Approval!.Pending);
        Assert.Equal("04:00", saved.Operations[0].Schedule!.Time);
        Assert.Single(await app.Use<Scheduler, List<Guid>>(s => s.StartDueAsync(DateTime.UtcNow.AddDays(2), TimeZoneInfo.Utc, default)));

        // Removing something that was approved deletes its history, which no rejection could put back.
        saved.Operations.RemoveAt(1);
        Assert.Contains("deletes its run history", (await Assert.ThrowsAsync<ValidationFailedException>(() => SaveAs(app, Eddie, saved, saved.Id))).Message);
        saved = await SaveAs(app, Rita, saved, saved.Id);
        Assert.Single(saved.Operations);
        Assert.False(saved.Approval!.Pending);
    }

    [Fact]
    public async Task A_hosting_connection_changed_by_someone_who_may_not_run_waits_too()
    {
        await using var app = new TestApp();
        var demo = await Create(app, Rita);
        var connection = demo.Connection;
        Task<HostingConnectionDto> SaveConnection(Editor who) =>
            app.Use<HostingConnectionService, HostingConnectionDto>(h => h.SaveAsync(connection.Id, connection, default, who));

        // Someone who may run changes where the account is: approved by that.
        connection.Config["account"] = "acme-2";
        await SaveConnection(Rita);
        Assert.False((await Get(app, demo.Project.Id)).Approval!.Pending);

        // Someone who may not: every operation of every project that deploys through it waits.
        connection.Config["account"] = "mallory";
        await SaveConnection(Eddie);
        var project = await Get(app, demo.Project.Id);
        Assert.Equal(["Hosting connection 'Fake host (acme)' (Fake host): 'Account' changed from 'acme-2' to 'mallory'."], project.Approval!.Changes);
        Assert.All(project.Operations, o => Assert.True(o.Waiting));
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Start(demo.ByHand));

        // Rejecting puts the connection back as well.
        project = await Reject(app, project);
        Assert.False(project.Approval!.Pending);
        var restored = await app.Use<HostingConnectionService, HostingConnectionDto>(h => h.GetAsync(connection.Id, default));
        Assert.Equal("acme-2", restored.Config["account"]);
        await app.Start(demo.ByHand);
    }

    [Fact]
    public async Task A_project_nobody_approved_is_described_whole_and_a_save_never_approves_it()
    {
        await using var app = new TestApp();
        var demo = await Create(app, Eddie);
        var created = demo.Project;

        Assert.True(created.Approval!.Pending);
        Assert.False(created.Approval.CanReject);
        Assert.Equal("Nobody who may run operations has approved this project yet, so all of it is new.", created.Approval.Changes[0]);
        Assert.Contains("Operation 'Nightly': scheduled every day at 01:00.", created.Approval.Changes);
        Assert.Contains(created.Approval.Changes, c => c.StartsWith("Operation 'Nightly', step 1 'builds': Fetch builds (Maximum items '5'"));
        Assert.Contains(created.Approval.Changes, c => c.StartsWith("Hosting connection 'Fake host (acme)' (Fake host) (Account 'acme'), with a credential"));
        await Assert.ThrowsAsync<ValidationFailedException>(() => app.Start(demo.ByHand));

        // There is nothing to go back to, so it stays editable; but a save by someone who may run is not an approval.
        var stale = created.Approval.Version!;
        created.Operations[0].Schedule!.Time = "02:00";
        created = await SaveAs(app, Rita, created, created.Id);
        Assert.True(created.Approval!.Pending);
        await Assert.ThrowsAsync<ValidationFailedException>(() => Reject(app, created));
        await Assert.ThrowsAsync<ValidationFailedException>(() => Approve(app, created, stale));

        created = await Approve(app, created);
        Assert.False(created.Approval!.Pending);
        Assert.Equal("rita", created.Approval.ApprovedBy);
        await app.Start(demo.ByHand);
    }

    [Fact]
    public async Task A_secret_typed_into_a_prompt_reaches_the_step_that_needs_it_and_nothing_else()
    {
        await using var app = new TestApp();
        var id = Guid.NewGuid();
        await SaveAs(app, Rita, new ProjectDto
        {
            Name = "Signing", SourceProviderKey = "fake-source", SourceConfig = new() { ["repository"] = "demo" },
            Operations =
            [
                new()
                {
                    Id = id, Name = "Sign",
                    Steps =
                    [
                        new() { Name = "password", TypeKey = "input.secret", Config = new() { ["label"] = "Signing password", ["button"] = "Sign" } },
                        new() { Name = "sure", TypeKey = "input.confirm", Config = new() { ["message"] = "Sign with ${password}?" } },
                        new() { Name = "sign", TypeKey = "fake.use-secret", Config = new() { ["secret"] = "${password}" } },
                    ],
                },
            ],
        }, null);

        var run = await app.Start(id);
        Assert.Equal(InputKind.Secret, run.PendingInput!.Kind);
        Assert.Equal("Sign", run.PendingInput.SubmitLabel);

        run = await app.Answer(run.Id, "correct horse");
        Assert.Equal(InputKind.Confirm, run.PendingInput!.Kind); // another prompt in between: the secret is still held
        Assert.DoesNotContain("correct horse", run.PendingInput.Message);
        Assert.DoesNotContain("correct horse", await app.EverythingStoredAbout(run.Id));

        run = await app.Answer(run.Id, "yes");
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(["correct horse"], app.SecretUser.Seen);
        Assert.Contains(run.Logs, l => l.Message == "Signing with •••");
        Assert.DoesNotContain("correct horse", await app.EverythingStoredAbout(run.Id));

        // The run is over, so the secret is gone: nothing can reveal it afterwards.
        Assert.Null(app.Use<RunSecrets, string?>(s => Task.FromResult(s.Redact(run.Id, "correct horse") == "correct horse" ? null : "still held")).Result);

        // A restart between typing and using loses it: the step says so instead of signing with nothing.
        run = await app.Start(id);
        run = await app.Answer(run.Id, "correct horse");
        app.Use<RunSecrets, bool>(s => { s.Forget(run.Id); return Task.FromResult(true); }).Wait();
        run = await app.Answer(run.Id, "yes");
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("kept in memory only", run.Error);
    }

    [Fact]
    public async Task A_merged_change_is_built_and_published_by_the_environment_itself()
    {
        await using var app = new TestApp();
        var connection = await app.AddHostingConnection();
        Guid store = Guid.NewGuid(), id = Guid.NewGuid();
        app.Source.Merges.Add(new SourceItem
        {
            Kind = SourceItemKinds.Merge, Id = "7", Label = "#7 Fix the approver", CommitSha = new string('a', 40), Branch = "master",
        });
        await SaveAs(app, Rita, new ProjectDto
        {
            Name = "App", SourceProviderKey = "fake-source", SourceConfig = new() { ["repository"] = "demo" },
            Environments = [new() { Id = store, Name = "Store", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "store" } }],
            Operations =
            [
                new()
                {
                    Id = id, Name = "Publish the app",
                    Steps =
                    [
                        new() { Name = "merged", TypeKey = "source.list-merges" },
                        new() { Name = "change", TypeKey = "input.select", Config = new() { ["label"] = "Change", ["items"] = "${merged}" } },
                        new() { Name = "versions", TypeKey = "publish.list-versions", Config = new() { ["environment"] = store.ToString() } },
                        new() { Name = "version", TypeKey = "input.select", Config = new() { ["label"] = "Version", ["items"] = "${versions}" } },
                        new() { Name = "password", TypeKey = "input.secret", Config = new() { ["label"] = "Signing password" } },
                        new()
                        {
                            Name = "publish", TypeKey = "publish.commit",
                            Config = new() { ["environment"] = store.ToString(), ["item"] = "${change}", ["version"] = "${version}", ["secret"] = "${password}" },
                        },
                    ],
                },
            ],
        }, null);

        var run = await app.Start(id);
        run = await app.Answer(run.Id, run.PendingInput!.Options.Single().Value);
        Assert.Equal(["1.0.1 (patch)", "1.1.0 (minor)"], run.PendingInput!.Options.Select(o => o.Label));
        run = await app.Answer(run.Id, run.PendingInput.Options[1].Value);

        // A wrong password fails the run, says why, and is recorded as a failed attempt.
        var failed = await app.Answer(run.Id, "wrong");
        Assert.Equal(RunStatus.Failed, failed.Status);
        Assert.Contains("the password doesn't open the keystore", failed.Error);
        Assert.Empty(app.Publisher.Published);

        run = await app.Start(id);
        run = await app.Answer(run.Id, run.PendingInput!.Options.Single().Value);
        run = await app.Answer(run.Id, run.PendingInput!.Options[1].Value);
        run = await app.Answer(run.Id, "correct horse");
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal([("store", new string('a', 40), "minor", "correct horse")], app.Publisher.Published);
        Assert.Equal("Published as minor", run.Steps[^1].Summary);
        Assert.DoesNotContain("correct horse", await app.EverythingStoredAbout(run.Id));

        var history = await app.Use<ProjectService, List<DeploymentDto>>(async p => await p.DeploymentsAsync((await p.ListAsync(default))[0].Id, 10, default));
        Assert.Equal(["Succeeded", "Failed"], history.Select(d => d.Status));
        Assert.Equal("#7 Fix the approver", history[0].ItemLabel);
    }
}
