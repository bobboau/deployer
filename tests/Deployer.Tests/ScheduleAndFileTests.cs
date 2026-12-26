using Deployer.Core;
using Deployer.Core.Engine;
using Deployer.Shared;

namespace Deployer.Tests;

public class ScheduleAndFileTests
{
    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void Times_of_day_are_in_the_servers_zone()
    {
        var daily = new ScheduleDto { Kind = ScheduleKind.Daily, Time = "02:30" };
        // 02:30 in Chicago is 08:30 UTC in winter and 07:30 UTC in summer.
        Assert.Equal(Utc(2026, 12, 24, 8, 30), ScheduleTimes.Next(daily, Utc(2026, 12, 24, 3), Chicago));
        Assert.Equal(Utc(2026, 12, 25, 8, 30), ScheduleTimes.Next(daily, Utc(2026, 12, 24, 8, 30), Chicago));
        Assert.Equal(Utc(2026, 7, 2, 7, 30), ScheduleTimes.Next(daily, Utc(2026, 7, 1, 12), Chicago));
    }

    [Fact]
    public void Weekly_monthly_and_interval_schedules()
    {
        var weekly = new ScheduleDto { Kind = ScheduleKind.Weekly, DayOfWeek = DayOfWeek.Sunday, Time = "04:00" };
        Assert.Equal(Utc(2026, 12, 27, 10), ScheduleTimes.Next(weekly, Utc(2026, 12, 24, 12), Chicago));

        var monthly = new ScheduleDto { Kind = ScheduleKind.Monthly, DayOfMonth = 1, Time = "03:00" };
        Assert.Equal(Utc(2027, 1, 1, 9), ScheduleTimes.Next(monthly, Utc(2026, 12, 24, 12), Chicago));

        // A month without a 31st uses its last day.
        var lastDay = new ScheduleDto { Kind = ScheduleKind.Monthly, DayOfMonth = 31, Time = "03:00" };
        Assert.Equal(Utc(2027, 2, 28, 9), ScheduleTimes.Next(lastDay, Utc(2027, 2, 1, 12), Chicago));

        var interval = new ScheduleDto { Kind = ScheduleKind.Interval, EveryMinutes = 15 };
        Assert.Equal(Utc(2026, 12, 24, 12, 15), ScheduleTimes.Next(interval, Utc(2026, 12, 24, 12), Chicago));
    }

    private static ProjectDto Project(params OperationDto[] operations) => new()
    {
        Name = "Demo", SourceProviderKey = "fake-source", SourceConfig = new() { ["repository"] = "demo" }, Operations = [.. operations],
    };

    private static Task<ProjectDto> Save(TestApp app, ProjectDto project, Guid? id = null) =>
        app.Use<ProjectService, ProjectDto>(p => id is { } existing ? p.UpdateAsync(existing, project, default) : p.CreateAsync(project, default));

    [Fact]
    public async Task A_due_schedule_starts_one_run_and_waits_for_it_to_finish()
    {
        await using var app = new TestApp();
        var saved = await Save(app, Project(new OperationDto
        {
            Id = Guid.NewGuid(), Name = "Nightly",
            Schedule = new() { Kind = ScheduleKind.Interval, EveryMinutes = 60 },
            Steps =
            [
                new() { Name = "builds", TypeKey = "source.list-builds" },
                new() { Name = "build", TypeKey = "input.select", Config = new() { ["label"] = "Build", ["items"] = "${builds}" } },
            ],
        }));
        var operation = saved.Operations[0];
        var first = operation.Schedule!.NextRunAt!.Value;
        Assert.InRange(first, DateTime.UtcNow.AddMinutes(59), DateTime.UtcNow.AddMinutes(61));

        Task<List<Guid>> Tick(DateTime now) => app.Use<Scheduler, List<Guid>>(s => s.StartDueAsync(now, TimeZoneInfo.Utc, default));

        Assert.Empty(await Tick(first.AddMinutes(-1)));

        // Long overdue (the server was down): it starts once, and the next start is counted from now.
        var late = first.AddHours(5);
        var started = Assert.Single(await Tick(late));
        var run = await app.Execute(started);
        Assert.Equal(RunStatus.WaitingForInput, run.Status);
        Assert.Equal("schedule", run.StartedBy);
        var after = (await app.Use<ProjectService, ProjectDto>(p => p.GetAsync(saved.Id, default))).Operations[0].Schedule!;
        Assert.Equal(late.AddMinutes(60), after.NextRunAt);

        // Still waiting for an answer when it is due again: that start is skipped, not queued up.
        Assert.Empty(await Tick(late.AddMinutes(61)));
        await app.Use<RunService, RunDto>(r => r.CancelAsync(started, default));
        Assert.Single(await Tick(late.AddMinutes(122)));

        // Saving the project unchanged keeps the planned time; switching the schedule off clears it.
        var again = await app.Use<ProjectService, ProjectDto>(p => p.GetAsync(saved.Id, default));
        var planned = again.Operations[0].Schedule!.NextRunAt;
        Assert.Equal(planned, (await Save(app, again, saved.Id)).Operations[0].Schedule!.NextRunAt);
        again.Operations[0].Schedule!.Enabled = false;
        Assert.Null((await Save(app, again, saved.Id)).Operations[0].Schedule!.NextRunAt);
        Assert.Empty(await Tick(late.AddDays(30)));
    }

    [Fact]
    public async Task A_schedule_changed_by_someone_who_may_not_run_waits_for_approval()
    {
        await using var app = new TestApp();
        var connection = await app.AddHostingConnection();
        var editor = new Editor("eddie", MayRun: false);
        var runner = new Editor("rita", MayRun: true);
        Guid staging = Guid.NewGuid(), production = Guid.NewGuid(), nightly = Guid.NewGuid();
        var project = Project(new OperationDto
        {
            Id = nightly, Name = "Nightly",
            Schedule = new() { Kind = ScheduleKind.Daily, Time = "01:00" },
            Steps =
            [
                new() { Name = "builds", TypeKey = "source.list-builds", Config = new() { ["limit"] = "5" } },
                new() { Name = "deploy", TypeKey = "deploy.artifact", Config = new() { ["environment"] = staging.ToString(), ["item"] = "${builds}" } },
            ],
        });
        project.Environments =
        [
            new() { Id = staging, Name = "Staging", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "stg" } },
            new() { Id = production, Name = "Production", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "prod" } },
        ];
        Task<ProjectDto> SaveAs(Editor who, ProjectDto dto, Guid? id) =>
            app.Use<ProjectService, ProjectDto>(p => id is { } existing ? p.UpdateAsync(existing, dto, default, who) : p.CreateAsync(dto, default, who));
        Task<List<Guid>> Tick() => app.Use<Scheduler, List<Guid>>(s => s.StartDueAsync(DateTime.UtcNow.AddDays(2), TimeZoneInfo.Utc, default));

        // Saved by someone who may run: approved by that, and it runs.
        var saved = await SaveAs(runner, project, null);
        var operation = saved.Operations[0];
        Assert.False(operation.ScheduleApproval!.Pending);
        Assert.Equal("rita", operation.ScheduleApproval.ApprovedBy);
        Assert.NotNull(operation.Schedule!.NextRunAt);

        // Someone who may not run saves it unchanged, or changes only the notes: it stays approved.
        operation.Notes = "Checked on Mondays.";
        saved = await SaveAs(editor, saved, saved.Id);
        Assert.False(saved.Operations[0].ScheduleApproval!.Pending);
        Assert.NotNull(saved.Operations[0].Schedule!.NextRunAt);

        // They change the time, where it deploys and one of the environments: it waits, and says exactly what changed.
        operation = saved.Operations[0];
        operation.Schedule!.Time = "03:30";
        operation.Steps[1].Config["environment"] = production.ToString();
        operation.Steps[0].Config.Remove("limit");
        operation.Steps.Insert(1, new() { Name = "tags", TypeKey = "source.list-tags" });
        saved.Environments[1].Config["target"] = "elsewhere";
        saved = await SaveAs(editor, saved, saved.Id);
        var approval = saved.Operations[0].ScheduleApproval!;
        Assert.True(approval.Pending);
        Assert.Equal("eddie", approval.RequestedBy);
        Assert.Null(saved.Operations[0].Schedule!.NextRunAt);
        Assert.Equal(
        [
            "Schedule changed from every day at 01:00 to every day at 03:30.",
            "Step 'builds': 'Maximum items' was cleared (it was '5').",
            "Step 'tags' was added: Fetch tags.",
            "Step 'deploy': 'Environment' changed from 'Staging' to 'Production'.",
            "Environment 'Production': 'Target' changed from 'prod' to 'elsewhere'.",
        ], approval.Changes);
        Assert.Empty(await Tick()); // nothing starts while it waits

        // An approval names what was looked at; a stale one is refused.
        var stale = approval.Version!;
        saved.Operations[0].Schedule!.Time = "04:00";
        saved = await SaveAs(editor, saved, saved.Id);
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            app.Use<ProjectService, ProjectDto>(p => p.ApproveScheduleAsync(nightly, stale, "rita", default)));
        approval = saved.Operations[0].ScheduleApproval!;
        Assert.Contains("Schedule changed from every day at 01:00 to every day at 04:00.", approval.Changes);

        saved = await app.Use<ProjectService, ProjectDto>(p => p.ApproveScheduleAsync(nightly, approval.Version!, "rita", default));
        Assert.False(saved.Operations[0].ScheduleApproval!.Pending);
        Assert.Equal("rita", saved.Operations[0].ScheduleApproval!.ApprovedBy);
        Assert.Single(await Tick());

        // Turning the schedule off needs nobody; turning it on again does, even unchanged.
        saved.Operations[0].Schedule!.Enabled = false;
        saved = await SaveAs(editor, saved, saved.Id);
        Assert.Null(saved.Operations[0].ScheduleApproval);
        saved.Operations[0].Schedule!.Enabled = true;
        saved = await SaveAs(editor, saved, saved.Id);
        Assert.Equal(["Schedule turned on: every day at 04:00."], saved.Operations[0].ScheduleApproval!.Changes);

        // Rejecting turns the schedule off.
        saved = await app.Use<ProjectService, ProjectDto>(p => p.RejectScheduleAsync(nightly, default));
        Assert.False(saved.Operations[0].Schedule!.Enabled);
        Assert.Null(saved.Operations[0].ScheduleApproval);
    }

    [Fact]
    public async Task A_new_scheduled_operation_from_someone_who_may_not_run_is_described_whole()
    {
        await using var app = new TestApp();
        var created = await app.Use<ProjectService, ProjectDto>(p => p.CreateAsync(Project(new OperationDto
        {
            Id = Guid.NewGuid(), Name = "Hourly", Schedule = new() { Kind = ScheduleKind.Interval, EveryMinutes = 60 },
            Steps = [new() { Name = "builds", TypeKey = "source.list-builds", Config = new() { ["limit"] = "3" } }],
        }), default, new Editor("eddie", MayRun: false)));

        var approval = created.Operations[0].ScheduleApproval!;
        Assert.True(approval.Pending);
        Assert.Equal("Schedule: every 60 minutes.", approval.Changes[1]);
        Assert.StartsWith("Step 1, 'builds': Fetch builds (Maximum items '3'", approval.Changes[2]);
    }

    [Fact]
    public async Task A_schedule_that_makes_no_sense_is_refused()
    {
        await using var app = new TestApp();
        var project = Project(new OperationDto
        {
            Id = Guid.NewGuid(), Name = "Nightly", Schedule = new() { Kind = ScheduleKind.Daily, Time = "half past two" },
            Steps = [new() { Name = "builds", TypeKey = "source.list-builds" }],
        });
        var error = await Assert.ThrowsAsync<ValidationFailedException>(() => Save(app, project));
        Assert.Contains(error.Errors, e => e.Contains("not a time of day"));
    }

    private static void Write(TestApp app, string path, DateTime written)
    {
        var full = Path.Combine(app.Files, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, new string('x', 4000) + path);
        File.SetLastWriteTimeUtc(full, written);
    }

    [Fact]
    public async Task File_steps_rotate_copies_inside_the_file_area()
    {
        await using var app = new TestApp();
        var day = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 9; i++) Write(app, $"backups/daily/db-{i}.bak", day.AddDays(i));
        Write(app, "backups/daily/notes.txt", day.AddDays(-50));
        Write(app, "incoming/export.sql", day.AddDays(20));

        var saved = await Save(app, Project(new OperationDto
        {
            Id = Guid.NewGuid(), Name = "Rotate",
            Steps =
            [
                new() { Name = "zipped", TypeKey = "file.compress", Config = new() { ["file"] = "incoming/export.sql" } },
                new() { Name = "again", TypeKey = "file.compress", Config = new() { ["file"] = "${zipped}" } },
                new() { Name = "stored", TypeKey = "file.move", Config = new() { ["file"] = "${again}", ["to"] = "backups/daily/db-{date}{ext}" } },
                new() { Name = "tidy", TypeKey = "file.keep-newest", Config = new() { ["folder"] = "backups/daily", ["pattern"] = "db-*", ["keep"] = "7" } },
                new() { Name = "latest", TypeKey = "file.newest", Config = new() { ["folder"] = "backups/daily", ["pattern"] = "db-*" } },
                new() { Name = "monthly", TypeKey = "file.copy", Config = new() { ["file"] = "${latest}", ["to"] = "backups/monthly/" } },
            ],
        }));
        var run = await app.Start(saved.Operations[0].Id);
        Assert.True(run.Status == RunStatus.Succeeded, run.Error);

        var stored = $"db-{DateTime.Now:yyyy-MM-dd}.zip";
        var daily = Directory.GetFiles(Path.Combine(app.Files, "backups/daily")).Select(Path.GetFileName).Order().ToArray();
        // The newest seven that match stay (the new one and db-3 to db-8); the file that does not match is untouched.
        Assert.Equal(new[] { "db-3.bak", "db-4.bak", "db-5.bak", "db-6.bak", "db-7.bak", "db-8.bak", stored, "notes.txt" }.Order(), daily);
        Assert.False(File.Exists(Path.Combine(app.Files, "incoming/export.sql")));
        Assert.True(File.Exists(Path.Combine(app.Files, "backups/monthly", stored)));
        Assert.Equal("Already compressed", run.Steps[1].Summary);
        Assert.Equal("Kept 7, deleted 3", run.Steps[3].Summary);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("backups/../../outside.txt")]
    [InlineData("link/passwd")]
    public async Task File_steps_cannot_leave_the_file_area(string path)
    {
        await using var app = new TestApp();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(app.Files)!, "outside.txt"), "secret");
        Directory.CreateSymbolicLink(Path.Combine(app.Files, "link"), "/etc");
        Write(app, "inside.txt", DateTime.UtcNow);

        var saved = await Save(app, Project(
            new OperationDto { Id = Guid.NewGuid(), Name = "Read", Steps = [new() { Name = "c", TypeKey = "file.copy", Config = new() { ["file"] = path, ["to"] = "stolen.txt" } }] },
            new OperationDto { Id = Guid.NewGuid(), Name = "Write", Steps = [new() { Name = "c", TypeKey = "file.copy", Config = new() { ["file"] = "inside.txt", ["to"] = path, ["overwrite"] = "true" } }] }));
        foreach (var operation in saved.Operations)
        {
            var run = await app.Start(operation.Id);
            Assert.Equal(RunStatus.Failed, run.Status);
            Assert.Contains("file area", run.Error);
        }
        Assert.False(File.Exists(Path.Combine(app.Files, "stolen.txt")));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(Path.GetDirectoryName(app.Files)!, "outside.txt")));
        File.Delete(Path.Combine(Path.GetDirectoryName(app.Files)!, "outside.txt"));
    }

    [Fact]
    public async Task An_environment_is_exported_to_a_file_and_a_failed_export_leaves_nothing()
    {
        await using var app = new TestApp();
        var connection = await app.AddHostingConnection();
        Guid good = Guid.NewGuid(), broken = Guid.NewGuid();
        var project = Project(
            new OperationDto { Id = Guid.NewGuid(), Name = "Backup", Steps =
            [
                new() { Name = "export", TypeKey = "data.export", Config = new() { ["environment"] = good.ToString(), ["to"] = "incoming/" } },
                new() { Name = "stored", TypeKey = "file.move", Config = new() { ["file"] = "${export}", ["to"] = "daily/{name}-{date}{ext}" } },
            ] },
            new OperationDto { Id = Guid.NewGuid(), Name = "Broken", Steps =
            [
                new() { Name = "export", TypeKey = "data.export", Config = new() { ["environment"] = broken.ToString(), ["to"] = "incoming/b{ext}" } },
            ] });
        project.Environments =
        [
            new() { Id = good, Name = "Live data", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "db1" } },
            new() { Id = broken, Name = "Broken", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "broken" } },
        ];
        var saved = await Save(app, project);

        var run = await app.Start(saved.Operations[0].Id);
        Assert.True(run.Status == RunStatus.Succeeded, run.Error);
        var stored = Path.Combine(app.Files, "daily", $"Live-data-{DateTime.Now:yyyy-MM-dd}.dump");
        Assert.Equal("export of db1 for acme", File.ReadAllText(stored));
        Assert.Empty(Directory.GetFiles(Path.Combine(app.Files, "incoming")));

        var failed = await app.Start(saved.Operations[1].Id);
        Assert.Equal(RunStatus.Failed, failed.Status);
        Assert.Contains("broke half way", failed.Error);
        Assert.Empty(Directory.GetFiles(Path.Combine(app.Files, "incoming")));
    }

    [Fact]
    public async Task Only_new_and_changed_files_are_downloaded_and_none_is_ever_removed()
    {
        await using var app = new TestApp();
        var connection = await app.AddHostingConnection();
        var storage = Guid.NewGuid();
        var day = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        app.RemoteFiles.Files["avatars/a.png"] = ("aaa", day);
        app.RemoteFiles.Files["avatars/deep/b.png"] = ("bbbb", day);
        app.RemoteFiles.Files["../escape.txt"] = ("no", day);

        var project = Project(new OperationDto { Id = Guid.NewGuid(), Name = "Mirror", Steps =
        [
            new() { Name = "fetch", TypeKey = "data.download-new", Config = new() { ["environment"] = storage.ToString(), ["folder"] = "mirror" } },
        ] });
        project.Environments = [new() { Id = storage, Name = "Storage", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "s" } }];
        var saved = await Save(app, project);

        var first = await app.Start(saved.Operations[0].Id);
        Assert.True(first.Status == RunStatus.Succeeded, first.Error);
        Assert.Equal(["avatars/a.png", "avatars/deep/b.png"], app.RemoteFiles.Opened.Order());
        Assert.Equal("bbbb", File.ReadAllText(Path.Combine(app.Files, "mirror/avatars/deep/b.png")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(app.Files)!, "escape.txt")));

        // Nothing changed: nothing is fetched again.
        app.RemoteFiles.Opened.Clear();
        await app.Start(saved.Operations[0].Id);
        Assert.Empty(app.RemoteFiles.Opened);

        // One changed, one new, one removed at the source: the first two are fetched, the third is kept.
        app.RemoteFiles.Files["avatars/a.png"] = ("AAA", day.AddDays(1));
        app.RemoteFiles.Files["new.txt"] = ("n", day);
        app.RemoteFiles.Files.Remove("avatars/deep/b.png");
        var third = await app.Start(saved.Operations[0].Id);
        Assert.Equal(["avatars/a.png", "new.txt"], app.RemoteFiles.Opened.Order());
        Assert.Equal("AAA", File.ReadAllText(Path.Combine(app.Files, "mirror/avatars/a.png")));
        Assert.True(File.Exists(Path.Combine(app.Files, "mirror/avatars/deep/b.png")));
        Assert.StartsWith("Downloaded 2", third.Steps[0].Summary);
    }
}
