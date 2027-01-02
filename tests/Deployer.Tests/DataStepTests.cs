using System.IO.Compression;
using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Core;
using Deployer.Shared;

namespace Deployer.Tests;

/// <summary>
/// The steps that work on an environment's data, and "Only when": together they let one operation deploy
/// as usual when a build changes nothing in the database, and rehearse the change first when it does.
/// </summary>
public class DataStepTests
{
    private static readonly Guid Site = Guid.NewGuid(), TestData = Guid.NewGuid(), LiveData = Guid.NewGuid(), Publish = Guid.NewGuid();

    /// <summary>A zip as a build would carry it: the files a database change needs.</summary>
    private static byte[] Package(params (string Name, string Text)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return stream.ToArray();
    }

    private static async Task<TestApp> App(bool replaceable = true, List<StepDto>? steps = null)
    {
        var app = new TestApp();
        app.Source.Builds.Clear();
        app.Source.Builds.Add(new()
        {
            Kind = SourceItemKinds.Build, Id = "7", Label = "Build 7", CommitSha = "abc",
            Artifacts = [new("site-7", "site.zip", "fake"), new("standin-7", "standin.zip", "fake"), new("scripts-7", "scripts.zip", "fake")],
        });
        app.Source.ArtifactBytes["scripts-7"] = Package(
            ("status.sql", "how many?"), ("upgrade.sql", "CHANGE"), ("unlock.sql", "UNLOCK"),
            ("schema.sql", "what is there?"), ("schema/after.json", """[{"kind":"table","name":"Posts","definition":"wide"}]"""));
        var connection = await app.AddHostingConnection();
        await app.Use<ProjectService, ProjectDto>(p => p.CreateAsync(new ProjectDto
        {
            Name = "Site",
            SourceProviderKey = "fake-source",
            SourceConfig = new() { ["repository"] = "demo" },
            Environments =
            [
                new() { Id = Site, Name = "Test site", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "site" } },
                new()
                {
                    Id = TestData, Name = "Test data", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target",
                    Config = new() { ["target"] = "testdata", ["replaceable"] = replaceable ? "true" : null },
                },
                new() { Id = LiveData, Name = "Live data", HostingConnectionId = connection.Id, TargetTypeKey = "fake-target", Config = new() { ["target"] = "livedata" } },
            ],
            Operations = [new() { Id = Publish, Name = "Publish to test", Steps = steps ?? Steps() }],
        }, default));
        return app;
    }

    private static List<StepDto> Steps() =>
    [
        new() { Name = "builds", TypeKey = "source.list-builds" },
        new() { Name = "build", TypeKey = "input.select", Config = new() { ["label"] = "Build", ["items"] = "${builds}" } },
        new() { Name = "files", TypeKey = "source.download", Config = new() { ["item"] = "${build}", ["artifact"] = "scripts*", ["to"] = "downloads/site" } },
        new() { Name = "status", TypeKey = "data.query", Config = new() { ["environment"] = TestData.ToString(), ["file"] = "${files.path}/status.sql" } },
        new()
        {
            Name = "standin", TypeKey = "deploy.artifact",
            Config = new() { ["environment"] = Site.ToString(), ["item"] = "${build}", ["artifact"] = "standin*", ["standIn"] = "true", ["onlyWhen"] = "${status.0.pending}" },
        },
        new()
        {
            Name = "refresh", TypeKey = "data.replace-with-copy",
            Config = new() { ["environment"] = TestData.ToString(), ["from"] = LiveData.ToString(), ["onlyWhen"] = "${status.0.pending}" },
        },
        new()
        {
            Name = "upgrade", TypeKey = "data.run-script",
            Config = new() { ["environment"] = TestData.ToString(), ["file"] = "${files.path}/upgrade.sql", ["onlyWhen"] = "${status.0.pending}" },
        },
        new()
        {
            Name = "check", TypeKey = "data.compare",
            Config = new()
            {
                ["environment"] = TestData.ToString(), ["file"] = "${files.path}/schema.sql", ["expected"] = "${files.path}/schema/after.json",
                ["keys"] = "kind, name", ["onlyWhen"] = "${status.0.pending}",
            },
        },
        new() { Name = "deploy", TypeKey = "deploy.artifact", Config = new() { ["environment"] = Site.ToString(), ["item"] = "${build}", ["artifact"] = "site*" } },
        new() { Name = "ok", TypeKey = "input.confirm", Config = new() { ["message"] = "Does it look right?", ["onlyWhen"] = "${status.0.pending}" } },
        new()
        {
            Name = "unlock", TypeKey = "data.run-script",
            Config = new() { ["environment"] = TestData.ToString(), ["file"] = "${files.path}/unlock.sql", ["onlyWhen"] = "${status.0.pending}" },
        },
    ];

    /// <summary>The status query answers with what the test says is pending; the structure query with one table.</summary>
    private static void Answers(TestApp app, int pending, string definition = "wide") => app.Data.Answer = (_, query) =>
        query == "how many?"
            ? new JsonArray(new JsonObject { ["pending"] = pending })
            : new JsonArray(new JsonObject { ["kind"] = "table", ["name"] = "Posts", ["definition"] = definition });

    [Fact]
    public async Task A_build_that_changes_nothing_in_the_data_is_only_deployed()
    {
        await using var app = await App();
        Answers(app, pending: 0);

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal([("site", "contents of site-7")], app.Target.Deployed);
        Assert.Equal(["query testdata"], app.Data.Done);
        Assert.Equal(["standin", "refresh", "upgrade", "check", "ok", "unlock"], run.Steps.Where(s => s.Summary == "Skipped").Select(s => s.Name));
        Assert.All(run.Steps, s => Assert.Equal(StepStatus.Succeeded, s.Status));
    }

    [Fact]
    public async Task A_build_that_changes_the_data_is_rehearsed_on_a_fresh_copy_behind_a_stand_in()
    {
        await using var app = await App();
        Answers(app, pending: 2);
        app.Data.Scripts["livedata"] = ["earlier"];

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        // Everything up to the question has happened, in this order; the unlock waits for the answer.
        Assert.Equal(RunStatus.WaitingForInput, run.Status);
        Assert.Equal("ok", run.Steps.Single(s => s.Status == StepStatus.WaitingForInput).Name);
        Assert.Equal([("site", "contents of standin-7"), ("site", "contents of site-7")], app.Target.Deployed);
        Assert.Equal(["query testdata", "copy livedata to testdata", "script testdata", "query testdata"], app.Data.Done);
        Assert.Equal(["earlier", "CHANGE"], app.Data.Scripts["testdata"]);
        Assert.Equal(["earlier"], app.Data.Scripts["livedata"]); // the copied one is only read
        Assert.Contains("is as expected", run.Steps.Single(s => s.Name == "check").Summary);

        run = await app.Answer(run.Id, "yes");

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(["earlier", "CHANGE", "UNLOCK"], app.Data.Scripts["testdata"]);
        Assert.Contains(run.Logs, l => l.Message == "ran on testdata");
    }

    [Fact]
    public async Task A_stand_in_does_not_count_as_the_item_having_been_deployed()
    {
        var steps = Steps();
        steps.RemoveRange(8, 3); // stop after the check: the build itself is never deployed
        steps.Add(new() { Name = "deployed", TypeKey = "deploy.list-deployed", Config = new() { ["environment"] = Site.ToString() } });
        await using var app = await App(steps: steps);
        Answers(app, pending: 1);

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal([("site", "contents of standin-7")], app.Target.Deployed);
        Assert.Equal("0 items", run.Steps.Single(s => s.Name == "deployed").Summary);

        // But it is what is there now, and the status says so until the build itself is deployed.
        var status = await app.Use<ProjectService, List<EnvironmentStatusDto>>(async p =>
            await p.EnvironmentStatusAsync((await p.ListAsync(default))[0].Id, default));
        Assert.True(status.Single(e => e.EnvironmentId == Site).CurrentIsStandIn);
    }

    [Fact]
    public async Task Only_an_environment_that_says_so_can_be_replaced_with_a_copy()
    {
        await using var app = await App(replaceable: false);
        Answers(app, pending: 1);

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("may not be replaced", run.Error);
        Assert.DoesNotContain(app.Data.Done, d => d.StartsWith("copy") || d.StartsWith("script"));
    }

    [Fact]
    public async Task A_script_that_fails_stops_the_run_before_the_build_is_deployed()
    {
        await using var app = await App();
        Answers(app, pending: 1);
        app.Source.ArtifactBytes["scripts-7"] = Package(("status.sql", "how many?"), ("upgrade.sql", "FAIL"));

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("The script said FAIL.", run.Error);
        Assert.Equal([("site", "contents of standin-7")], app.Target.Deployed);
    }

    [Fact]
    public async Task Differences_from_what_is_expected_are_reported_and_the_run_carries_on()
    {
        await using var app = await App();
        Answers(app, pending: 1, definition: "narrow");

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.WaitingForInput, run.Status);
        Assert.Equal("1 difference in Test data", run.Steps.Single(s => s.Name == "check").Summary);
        Assert.Contains(run.Logs, l => l.Message == "changed: table Posts (definition: expected 'wide', found 'narrow')");
    }

    [Fact]
    public async Task Differences_stop_the_run_when_the_step_says_they_must()
    {
        var steps = Steps();
        steps.Single(s => s.Name == "check").Config["fail"] = "true";
        await using var app = await App(steps: steps);
        Answers(app, pending: 1, definition: "narrow");

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("1 difference in Test data", run.Error);
        Assert.Equal([("site", "contents of standin-7")], app.Target.Deployed);
    }

    [Fact]
    public async Task A_download_replaces_what_the_last_one_left_and_never_empties_a_folder_it_did_not_make()
    {
        await using var app = await App();
        Answers(app, pending: 0);

        var first = await app.Answer((await app.Start(Publish)).Id, "build:7");
        var folder = Path.Combine(app.Files, "downloads", "site", first.Id.ToString("N"));
        Assert.Equal("CHANGE", File.ReadAllText(Path.Combine(folder, "upgrade.sql")));
        Assert.True(File.Exists(Path.Combine(folder, "schema", "after.json")));

        // The next run gets a folder of its own; the first run's files are not touched while they are recent.
        app.Source.ArtifactBytes["scripts-7"] = Package(("status.sql", "how many?"));
        var second = await app.Answer((await app.Start(Publish)).Id, "build:7");
        Assert.False(File.Exists(Path.Combine(app.Files, "downloads", "site", second.Id.ToString("N"), "upgrade.sql")));
        Assert.True(File.Exists(Path.Combine(folder, "upgrade.sql")));

        // A download long past is cleared away by the next one.
        Directory.SetCreationTimeUtc(folder, DateTime.UtcNow.AddDays(-8));
        if (Directory.GetCreationTimeUtc(folder) < DateTime.UtcNow.AddDays(-7)) // not every file system keeps it
        {
            await app.Answer((await app.Start(Publish)).Id, "build:7");
            Assert.False(Directory.Exists(folder));
        }

        // A folder holding somebody else's files is left alone.
        Directory.Delete(Path.Combine(app.Files, "downloads", "site"), recursive: true);
        Directory.CreateDirectory(Path.Combine(app.Files, "downloads", "site"));
        File.WriteAllText(Path.Combine(app.Files, "downloads", "site", "precious.txt"), "keep");
        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("already holds files", run.Error);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(app.Files, "downloads", "site", "precious.txt")));
    }

    [Fact]
    public async Task A_run_that_waits_uses_the_files_it_downloaded_not_those_of_a_later_run()
    {
        await using var app = await App();
        Answers(app, pending: 1);
        var waiting = await app.Answer((await app.Start(Publish)).Id, "build:7");
        Assert.Equal(RunStatus.WaitingForInput, waiting.Status); // at "Does it look right?", with unlock.sql still to run

        app.Source.ArtifactBytes["scripts-7"] = Package(
            ("status.sql", "how many?"), ("upgrade.sql", "OTHER CHANGE"), ("unlock.sql", "OTHER UNLOCK"),
            ("schema.sql", "what is there?"), ("schema/after.json", """[{"kind":"table","name":"Posts","definition":"wide"}]"""));
        await app.Answer((await app.Start(Publish)).Id, "build:7");

        var run = await app.Answer(waiting.Id, "yes");
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("UNLOCK", app.Data.Scripts["testdata"][^1]);
    }

    [Fact]
    public async Task Only_when_that_leads_nowhere_fails_the_run_instead_of_skipping()
    {
        var steps = Steps();
        steps.Single(s => s.Name == "upgrade").Config["onlyWhen"] = "${status.0.pendng}";
        await using var app = await App(steps: steps);
        Answers(app, pending: 1);

        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("there is no 'pendng'", run.Error);
        Assert.DoesNotContain("script testdata", app.Data.Done);
        Assert.DoesNotContain(app.Target.Deployed, d => d.Contents == "contents of site-7"); // the build was not deployed

        // A query that returns no row at all is a mistake too, not a "no".
        await using var empty = await App();
        empty.Data.Answer = (_, _) => [];
        run = await empty.Answer((await empty.Start(Publish)).Id, "build:7");
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("item 0 of a list that has 0", run.Error);
    }

    [Fact]
    public async Task A_step_that_depends_on_a_skipped_step_is_skipped_and_only_when_must_be_one_reference()
    {
        var steps = Steps();
        steps.Single(s => s.Name == "ok").Config["onlyWhen"] = "${check.matches}"; // check is skipped when nothing is pending
        await using var app = await App(steps: steps);
        Answers(app, pending: 0);
        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("Skipped", run.Steps.Single(s => s.Name == "ok").Summary);

        steps = Steps();
        steps.Single(s => s.Name == "deploy").Config["onlyWhen"] = "yes";
        var error = await Assert.ThrowsAsync<ValidationFailedException>(() => App(steps: steps));
        Assert.Contains(error.Errors, e => e.Contains("Only when must be one reference"));
    }

    [Fact]
    public async Task A_script_is_all_or_nothing_unless_the_step_says_to_keep_what_was_done()
    {
        var steps = Steps();
        steps.Single(s => s.Name == "unlock").Config["partial"] = "true";
        await using var app = await App(steps: steps);
        Answers(app, pending: 1);
        var run = await app.Answer((await app.Start(Publish)).Id, "build:7");
        run = await app.Answer(run.Id, "yes");
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal([true, false], app.Data.AllOrNothing); // upgrade, then unlock
    }

    [Fact]
    public async Task Only_when_is_checked_like_any_other_reference_and_described_to_the_approver()
    {
        var steps = Steps();
        steps.Single(s => s.Name == "deploy").Config["onlyWhen"] = "${nothing.0.pending}";
        var error = await Assert.ThrowsAsync<ValidationFailedException>(() => App(steps: steps));
        Assert.Contains(error.Errors, e => e.Contains("Only when refers to '${nothing}'"));

        await using var app = await App();
        var catalog = app.Use<ProviderRegistry, CatalogDto>(r => Task.FromResult(r.Catalog));
        Assert.All((await catalog).StepTypes, t => Assert.Equal("onlyWhen", t.Fields[^1].Key));
    }

    [Theory]
    [InlineData("0", false), InlineData("1", true), InlineData("false", false), InlineData("true", true)]
    [InlineData("\"\"", false), InlineData("\"no\"", false), InlineData("\"x\"", true), InlineData("[]", false), InlineData("[1]", true), InlineData("null", false)]
    public void What_counts_as_true_for_only_when(string json, bool expected)
    {
        var isTrue = typeof(ProjectService).Assembly.GetType("Deployer.Core.Steps.ConditionalStep")!.GetMethod("IsTrue")!;
        Assert.Equal(expected, (bool)isTrue.Invoke(null, [JsonNode.Parse(json)])!);
    }
}
