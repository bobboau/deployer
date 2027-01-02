using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Core.Engine;
using Deployer.Shared;

namespace Deployer.Core.Steps;

// Steps for environments that hold data (a database). They know nothing of what the data is: the queries
// and scripts are files, normally ones a build of the project carries and "Download artifact" has fetched.
// So a project decides what "is there anything to change", "does the structure look as expected" and
// "make the change" mean, and these steps only ask, compare and run.

internal static class DataTools
{
    public const string Category = "Data";

    public static FieldDescriptor File(string label, string help, string placeholder) => new()
    {
        Key = "file", Label = label, Required = true, Kind = FieldKind.Expression, Placeholder = placeholder,
        Help = help + " A path inside the server's file area, usually inside the folder a 'Download artifact' step made.",
    };

    public static string Read(IStepContext context, string key)
    {
        var path = context.Config.RequireFile(key);
        var full = context.Files.Resolve(path);
        if (!System.IO.File.Exists(full)) throw new StepFailedException($"There is no file '{path}'.");
        return System.IO.File.ReadAllText(full);
    }

    /// <summary>A value as the text it is compared and shown by; nothing and an empty text are the same.</summary>
    public static string Text(JsonNode? value) => value switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => value.ToJsonString(),
    };
}

public sealed class DownloadArtifactStep : IOperationStep
{
    /// <summary>Marks a folder as one this step made, so that it only ever empties folders of its own.</summary>
    private const string Marker = ".downloaded-artifact";
    private static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);

    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "source.download",
        DisplayName = "Download artifact",
        Category = StepFields.Source,
        Description = "Downloads an artifact of a release or build into a folder of the server's file area and unpacks it, "
                      + "so that later steps can use the files it carries (scripts to run on a database, for example). "
                      + "Each run gets a folder of its own inside the one named here, so a run only ever uses the files "
                      + "it downloaded itself; downloads older than a week are removed.",
        Output = "This run's folder: ${name.path}, and ${name.files}, the names of the files in it. Refer to one file as ${name.path}/file.sql.",
        Fields =
        [
            StepFields.Item("The release or build whose artifact to download."),
            new()
            {
                Key = "artifact", Label = "Artifact name", Placeholder = "scripts-*",
                Help = "Which of the item's artifacts to download; * is a wildcard. Leave blank when there is only one.",
            },
            new()
            {
                Key = "to", Label = "Folder", Required = true, Placeholder = "downloads/site/scripts",
                Help = "Where the files go, inside the server's file area. A folder for this step alone: it holds one "
                       + "folder per run, and old ones are removed.",
            },
            new()
            {
                Key = "unwrap", Label = "Unwrap inner archive", Kind = FieldKind.Boolean,
                Help = "When the artifact is a zip containing exactly one zip, unpack the inner one.",
            },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var item = context.Config.RequireItem("item");
        var artifact = ArtifactTools.Select(item, context.Config.GetString("artifact"));
        var relative = context.Config.RequireString("to");
        var home = new DirectoryInfo(context.Files.Resolve(relative));

        if (home.Exists && home.EnumerateFileSystemInfos().Any() && !System.IO.File.Exists(Path.Combine(home.FullName, Marker)))
            throw new StepFailedException($"'{relative}' already holds files that a download did not put there. Choose a folder for this step alone.");
        home.Create();
        System.IO.File.WriteAllText(Path.Combine(home.FullName, Marker), "");

        // One folder per run: a run that waits at a prompt must find the files it downloaded, not those of
        // a run that started after it. Folders of runs long over are cleared away.
        foreach (var old in home.EnumerateDirectories().Where(d => d.CreationTimeUtc < DateTime.UtcNow - KeptFor))
        {
            try { old.Delete(recursive: true); } catch (IOException) { }
        }
        relative = relative.Replace('\\', '/').TrimEnd('/') + "/" + context.RunId.ToString("N");
        var folder = new DirectoryInfo(context.Files.Resolve(relative));
        if (folder.Exists) folder.Delete(recursive: true);
        folder.Create();

        var download = Path.Combine(Path.GetTempPath(), "deployer", "download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(download)!);
        try
        {
            context.Log($"Downloading artifact '{artifact.Name}' of '{item.Label}'.");
            await using (var from = await context.Source.OpenArtifactAsync(artifact, ct))
            await using (var to = System.IO.File.Create(download))
            {
                await from.CopyToAsync(to, ct);
            }

            var archive = context.Config.GetBool("unwrap") ? ArtifactTools.UnwrapInnerArchive(download, context.Log) : download;
            try
            {
                // Refuses entries that would land outside the folder.
                ZipFile.ExtractToDirectory(archive, folder.FullName, overwriteFiles: true);
            }
            catch (InvalidDataException)
            {
                context.Log("The artifact is not a zip archive; keeping it as one file.");
                System.IO.File.Copy(archive, Path.Combine(folder.FullName, Path.GetFileName(artifact.Name)), overwrite: true);
            }
            finally
            {
                if (archive != download) System.IO.File.Delete(archive);
            }
        }
        finally
        {
            System.IO.File.Delete(download);
        }

        var files = folder.EnumerateFiles("*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder.FullName, f.FullName).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToList();
        context.Log($"Unpacked {files.Count} file{(files.Count == 1 ? "" : "s")} into '{relative}'.");
        var output = new JsonObject
        {
            ["path"] = context.Files.Describe(folder.FullName)["path"]!.ToString().TrimEnd('/'),
            ["files"] = new JsonArray([.. files.Select(f => (JsonNode?)JsonValue.Create(f))]),
        };
        return new StepResult.Completed(output, $"{files.Count} file{(files.Count == 1 ? "" : "s")} of {item.Label}");
    }
}

public sealed class QueryDataStep : IOperationStep
{
    private const int MaximumRows = 500;

    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "data.query",
        DisplayName = "Query data",
        Category = DataTools.Category,
        Description = "Runs a query from a file against one of the project's environments that holds data (a database) "
                      + "and keeps the rows it returns for later steps. What the query does is undone afterwards, and the "
                      + "step fails if the file got round that. To be certain a query can only ask, give the "
                      + "environment's connection a login that may only read.",
        Output = "The rows, as a list. ${name.0.column} is a column of the first row; use it in another step's 'Only when'.",
        Fields =
        [
            StepFields.Environment("What to ask."),
            DataTools.File("Query file", "The file holding the query.", "${files.path}/status.sql"),
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var rows = await context.Deployments.QueryAsync(environment, DataTools.Read(context, "file"), ct);
        if (rows.Count > MaximumRows)
            throw new StepFailedException($"The query returned {rows.Count} rows; this step keeps at most {MaximumRows}. Use 'Compare data with expected' for long lists.");

        if (rows.Count == 1 && rows[0] is JsonObject only)
            foreach (var (column, value) in only) context.Log($"{column}: {DataTools.Text(value)}");
        return new StepResult.Completed(rows, $"{rows.Count} row{(rows.Count == 1 ? "" : "s")} from {context.Deployments.EnvironmentName(environment)}");
    }
}

public sealed class CompareDataStep : IOperationStep
{
    private const int MaximumListed = 200;

    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "data.compare",
        DisplayName = "Compare data with expected",
        Category = DataTools.Category,
        Description = "Runs a query from a file against an environment that holds data and compares the rows with the "
                      + "ones a second file says to expect (a JSON list of rows). Use it to check that a database's "
                      + "structure is what a build expects, before and after changing it. Differences are listed in "
                      + "the log; by default the run carries on and the person running it decides.",
        Output = "${name.matches} (true or false), ${name.count} and ${name.differences}: a list of state (missing, unexpected or changed), key and detail.",
        Fields =
        [
            StepFields.Environment("What to check."),
            DataTools.File("Query file", "The file holding the query.", "${files.path}/schema.sql"),
            new()
            {
                Key = "expected", Label = "Expected rows file", Required = true, Kind = FieldKind.Expression,
                Placeholder = "${files.path}/schema/${status.0.expected}.json",
                Help = "A JSON list of the rows the query should return. A path inside the server's file area.",
            },
            new()
            {
                Key = "keys", Label = "Key columns", Placeholder = "kind, name",
                Help = "The columns that say which thing a row is about, separated by commas. Rows with the same key "
                       + "but other values are reported as changed. Empty: rows are only ever missing or unexpected.",
            },
            new()
            {
                Key = "fail", Label = "Fail on differences", Kind = FieldKind.Boolean,
                Help = "On: the run stops when there is any difference. Off: differences are reported and the run carries on.",
            },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var name = context.Deployments.EnvironmentName(environment);
        var expectedPath = context.Config.RequireFile("expected");
        JsonArray expected;
        try
        {
            expected = JsonNode.Parse(DataTools.Read(context, "expected")) as JsonArray
                       ?? throw new StepFailedException($"'{expectedPath}' is not a JSON list of rows.");
        }
        catch (JsonException)
        {
            throw new StepFailedException($"'{expectedPath}' is not a JSON list of rows.");
        }
        var actual = await context.Deployments.QueryAsync(environment, DataTools.Read(context, "file"), ct);
        var keys = (context.Config.GetString("keys") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var differences = Differences(Rows(expected), Rows(actual), keys);
        foreach (var difference in differences.Take(MaximumListed))
            context.Log($"{difference.State}: {difference.Key}{(difference.Detail.Length == 0 ? "" : " (" + difference.Detail + ")")}");
        if (differences.Count > MaximumListed) context.Log($"… and {differences.Count - MaximumListed} more.");

        var summary = differences.Count == 0
            ? $"{name} is as expected ({actual.Count} rows)"
            : $"{differences.Count} difference{(differences.Count == 1 ? "" : "s")} in {name}";
        if (differences.Count > 0 && context.Config.GetBool("fail"))
            throw new StepFailedException($"{summary}. They are listed in the log above.");

        return new StepResult.Completed(new JsonObject
        {
            ["matches"] = differences.Count == 0,
            ["count"] = differences.Count,
            ["differences"] = new JsonArray([.. differences.Take(MaximumListed).Select(d => (JsonNode?)new JsonObject
            {
                ["state"] = d.State, ["key"] = d.Key, ["detail"] = d.Detail,
            })]),
        }, summary);
    }

    internal sealed record Difference(string State, string Key, string Detail);

    private static List<SortedDictionary<string, string>> Rows(JsonArray rows) =>
        [.. rows.OfType<JsonObject>().Select(r => new SortedDictionary<string, string>(
            r.ToDictionary(p => p.Key, p => DataTools.Text(p.Value)), StringComparer.OrdinalIgnoreCase))];

    internal static List<Difference> Differences(
        List<SortedDictionary<string, string>> expected, List<SortedDictionary<string, string>> actual, string[] keys)
    {
        string Key(SortedDictionary<string, string> row) => keys.Length == 0
            ? Whole(row)
            : string.Join(" ", keys.Select(k => row.GetValueOrDefault(k, "")));
        static string Whole(SortedDictionary<string, string> row) => string.Join(", ", row.Where(p => p.Value.Length > 0).Select(p => $"{p.Key} {p.Value}"));

        var wanted = expected.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
        var found = actual.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
        var result = new List<Difference>();
        foreach (var key in wanted.Keys.Union(found.Keys).Order(StringComparer.Ordinal))
        {
            var want = wanted.GetValueOrDefault(key) ?? [];
            var have = found.GetValueOrDefault(key) ?? [];
            if (want.Count == 1 && have.Count == 1)
            {
                var changed = want[0].Keys.Union(have[0].Keys, StringComparer.OrdinalIgnoreCase)
                    .Where(c => want[0].GetValueOrDefault(c, "") != have[0].GetValueOrDefault(c, ""))
                    .Select(c => $"{c}: expected '{want[0].GetValueOrDefault(c, "")}', found '{have[0].GetValueOrDefault(c, "")}'").ToList();
                if (changed.Count > 0) result.Add(new Difference("changed", key, string.Join("; ", changed)));
                continue;
            }
            // Several rows share the key (or one side has none): match them whole.
            var left = want.Select(Whole).ToList();
            foreach (var row in have.Select(Whole))
            {
                if (!left.Remove(row)) result.Add(new Difference("unexpected", key, keys.Length == 0 ? "" : row));
            }
            result.AddRange(left.Select(row => new Difference("missing", key, keys.Length == 0 ? "" : row)));
        }
        return result;
    }
}

public sealed class RunScriptStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "data.run-script",
        DisplayName = "Run script on data",
        Category = DataTools.Category,
        Description = "Runs a script from a file against one of the project's environments that holds data (a database). "
                      + "Unlike a query, what the script does stays done. The run stops if the script fails, and then "
                      + "nothing the script did is kept, unless 'Keep what was done' is on.",
        Fields =
        [
            StepFields.Environment("What the script changes."),
            DataTools.File("Script file", "The file holding the script.", "${files.path}/upgrade.sql"),
            new()
            {
                Key = "partial", Label = "Keep what was done when it fails", Kind = FieldKind.Boolean,
                Help = "Off: the script is all or nothing; if any part fails, the data is as it was before. "
                       + "On: each part of the script is kept as soon as it is done, so a failure leaves the data half "
                       + "changed. Only for a script holding something that cannot be undone as a whole.",
            },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var path = context.Config.RequireFile("file");
        await context.Deployments.RunScriptAsync(environment, DataTools.Read(context, "file"), allOrNothing: !context.Config.GetBool("partial"), ct);
        return new StepResult.Completed(Summary: $"{Path.GetFileName(path)} → {context.Deployments.EnvironmentName(environment)}");
    }
}

public sealed class ReplaceWithCopyStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "data.replace-with-copy",
        DisplayName = "Replace with a copy",
        Category = DataTools.Category,
        Description = "Replaces everything one environment holds with a copy of what another holds: a test database "
                      + "with a fresh copy of the live one, for example. What the replaced environment held is gone. "
                      + "It only works on an environment whose own settings say it may be replaced.",
        Fields =
        [
            StepFields.Environment("What is replaced. Everything it holds now is lost."),
            new()
            {
                Key = "from", Label = "Copy of", Kind = FieldKind.Environment, Required = true,
                Help = "What to copy. It is only read.",
            },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var from = context.Config.RequireEnvironment("from");
        await context.Deployments.ReplaceWithCopyAsync(environment, from, ct);
        return new StepResult.Completed(Summary:
            $"{context.Deployments.EnvironmentName(environment)} is now a copy of {context.Deployments.EnvironmentName(from)}");
    }
}
