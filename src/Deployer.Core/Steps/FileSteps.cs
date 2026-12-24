using System.IO.Compression;
using System.IO.Enumeration;
using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core.Steps;

/// <summary>What the file steps share. Every path is inside the server's file area (see FileArea).</summary>
internal static class FileTools
{
    public const string Category = "Files";
    public const string FileOutput = "The file: ${name.path}, ${name.name}, ${name.size}.";

    public static FieldDescriptor File(string help) => new()
    {
        Key = "file", Label = "File", Required = true, Kind = FieldKind.Expression, Placeholder = "${export}",
        Help = help + " The result of an earlier step that produced a file, or a path inside the server's file area.",
    };

    public static FieldDescriptor Folder(string help) => new()
    {
        Key = "folder", Label = "Folder", Required = true, Placeholder = "backups/site/daily",
        Help = help + " A path inside the server's file area.",
    };

    public static FieldDescriptor Pattern(string help) => new()
    {
        Key = "pattern", Label = "Name pattern", Placeholder = "*.zip",
        Help = help + " * stands for any text. Empty: every file.",
    };

    public static FieldDescriptor Destination() => new()
    {
        Key = "to", Label = "To", Required = true, Placeholder = "backups/site/daily/site-{date}{ext}",
        Help = "Where it goes, inside the server's file area. End with / to keep the file's name. In the name, "
               + "{date} is today (2026-12-24), {month} 2026-12, {year} 2026, {time} 0215, {name} the file's own name "
               + "without its ending and {ext} its ending (.zip).",
    };

    public static FieldDescriptor Overwrite() => new()
    {
        Key = "overwrite", Label = "Replace an existing file", Kind = FieldKind.Boolean,
        Help = "Off: the step fails if a file with that name is already there.",
    };

    /// <summary>The files of a folder that match, newest first. A folder that does not exist has none.</summary>
    public static List<FileInfo> Matching(IStepContext context)
    {
        var folder = new DirectoryInfo(context.Files.Resolve(context.Config.RequireString("folder")));
        var pattern = context.Config.GetString("pattern") is { } typed && typed.Trim().Length > 0 ? typed.Trim() : "*";
        if (pattern.Contains('/') || pattern.Contains('\\'))
            throw new StepFailedException("The name pattern matches file names only; put the folder in 'Folder'.");
        if (!folder.Exists) return [];
        return [.. folder.EnumerateFiles()
            .Where(f => f.LinkTarget is null && FileSystemName.MatchesSimpleExpression(pattern, f.Name, ignoreCase: true))
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal)];
    }

    public static FileInfo Existing(IStepContext context)
    {
        var path = context.Config.RequireFile("file");
        var file = new FileInfo(context.Files.Resolve(path));
        return file.Exists ? file : throw new StepFailedException($"There is no file '{path}'.");
    }

    /// <summary>The full destination path for a file, with the name placeholders filled in.</summary>
    public static string DestinationFor(IStepContext context, FileInfo source, DateTime now) =>
        DestinationFor(context, Path.GetFileNameWithoutExtension(source.Name), source.Extension, now);

    /// <summary>The same for a file that does not exist yet, given what {name} and {ext} stand for.</summary>
    public static string DestinationFor(IStepContext context, string name, string extension, DateTime now)
    {
        var to = context.Config.RequireString("to").Replace('\\', '/').Trim();
        if (to.EndsWith('/')) to += "{name}{ext}";
        to = to
            .Replace("{date}", now.ToString("yyyy-MM-dd")).Replace("{month}", now.ToString("yyyy-MM"))
            .Replace("{year}", now.ToString("yyyy")).Replace("{time}", now.ToString("HHmm"))
            .Replace("{name}", name).Replace("{ext}", extension);
        return context.Files.Resolve(to);
    }

    public static void Place(IStepContext context, FileInfo source, string destination, bool move)
    {
        if (string.Equals(source.FullName, destination, StringComparison.Ordinal))
            throw new StepFailedException("The destination is the file itself.");
        var overwrite = context.Config.GetBool("overwrite");
        if (System.IO.File.Exists(destination) && !overwrite)
            throw new StepFailedException($"'{Relative(context, destination)}' already exists. Turn on 'Replace an existing file' to overwrite it.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (move) source.MoveTo(destination, overwrite);
        else source.CopyTo(destination, overwrite);
    }

    public static string Relative(IStepContext context, string fullPath) => context.Files.Describe(fullPath)["path"]!.ToString();

    public static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.0} MB" : $"{bytes / 1024.0:0.0} KB";
}

public sealed class CopyFileStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "file.copy",
        DisplayName = "Copy file",
        Category = FileTools.Category,
        Description = "Copies a file to another place or name. The original stays.",
        Output = "The copy. " + FileTools.FileOutput,
        Fields = [FileTools.File("The file to copy."), FileTools.Destination(), FileTools.Overwrite()],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var source = FileTools.Existing(context);
        var destination = FileTools.DestinationFor(context, source, DateTime.Now);
        FileTools.Place(context, source, destination, move: false);
        var path = FileTools.Relative(context, destination);
        context.Log($"Copied '{FileTools.Relative(context, source.FullName)}' to '{path}'.");
        return Task.FromResult<StepResult>(new StepResult.Completed(context.Files.Describe(destination), path));
    }
}

public sealed class MoveFileStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "file.move",
        DisplayName = "Move or rename file",
        Category = FileTools.Category,
        Description = "Moves a file to another place, gives it another name, or both.",
        Output = "The file where it is now. " + FileTools.FileOutput,
        Fields = [FileTools.File("The file to move."), FileTools.Destination(), FileTools.Overwrite()],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var source = FileTools.Existing(context);
        var from = FileTools.Relative(context, source.FullName);
        var destination = FileTools.DestinationFor(context, source, DateTime.Now);
        FileTools.Place(context, source, destination, move: true);
        var path = FileTools.Relative(context, destination);
        context.Log($"Moved '{from}' to '{path}'.");
        return Task.FromResult<StepResult>(new StepResult.Completed(context.Files.Describe(destination), path));
    }
}

public sealed class CompressFileStep : IOperationStep
{
    /// <summary>Endings of files that are compressed already; zipping them again gains nothing.</summary>
    private static readonly HashSet<string> Compressed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".7z", ".rar", ".bacpac", ".dacpac", ".nupkg", ".jar",
    };

    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "file.compress",
        DisplayName = "Compress file",
        Category = FileTools.Category,
        Description = "Replaces a file with a zip of it (name.ext becomes name.ext.zip). A file that is already "
                      + "compressed (.zip, .gz, .7z, .bacpac and the like) is left as it is.",
        Output = "The compressed file, or the same file if it was compressed already. " + FileTools.FileOutput,
        Fields = [FileTools.File("The file to compress.")],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var source = FileTools.Existing(context);
        if (Compressed.Contains(source.Extension))
        {
            context.Log($"'{source.Name}' is already compressed; left as it is.");
            return new StepResult.Completed(context.Files.Describe(source.FullName), "Already compressed");
        }

        var destination = source.FullName + ".zip";
        var before = source.Length;
        try
        {
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            var entry = archive.CreateEntry(source.Name, CompressionLevel.Optimal);
            entry.LastWriteTime = source.LastWriteTime;
            await using var input = source.OpenRead();
            await using var target = entry.Open();
            await input.CopyToAsync(target, ct);
        }
        catch
        {
            try { File.Delete(destination); } catch (IOException) { }
            throw;
        }
        File.SetLastWriteTimeUtc(destination, source.LastWriteTimeUtc);
        source.Delete();
        var after = new FileInfo(destination).Length;
        context.Log($"Compressed '{source.Name}': {FileTools.Size(before)} to {FileTools.Size(after)}.");
        return new StepResult.Completed(context.Files.Describe(destination), $"{FileTools.Size(before)} → {FileTools.Size(after)}");
    }
}

public sealed class NewestFileStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "file.newest",
        DisplayName = "Find newest file",
        Category = FileTools.Category,
        Description = "Finds the most recently written file in a folder. Fails if there is none.",
        Output = FileTools.FileOutput,
        Fields = [FileTools.Folder("Where to look."), FileTools.Pattern("Which files count.")],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var newest = FileTools.Matching(context).FirstOrDefault()
                     ?? throw new StepFailedException($"There is no matching file in '{context.Config.RequireString("folder")}'.");
        return Task.FromResult<StepResult>(new StepResult.Completed(
            context.Files.Describe(newest.FullName), $"{newest.Name} ({newest.LastWriteTime:yyyy-MM-dd HH:mm})"));
    }
}

public sealed class KeepNewestFilesStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "file.keep-newest",
        DisplayName = "Keep newest files",
        Category = FileTools.Category,
        Description = "Deletes all but the most recently written files in a folder. Use it after adding a file, "
                      + "to keep the last 7 daily copies, for example.",
        Output = "What happened: ${name.kept} and ${name.deleted} (lists of file names).",
        Fields =
        [
            FileTools.Folder("The folder to tidy."),
            FileTools.Pattern("Which files count; the others are never touched."),
            new()
            {
                Key = "keep", Label = "How many to keep", Required = true, Kind = FieldKind.Number, Placeholder = "7",
                Help = "The newest this many matching files stay; older ones are deleted.",
            },
        ],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var keep = context.Config.GetInt("keep", -1);
        if (keep < 1) throw new StepFailedException("'How many to keep' must be 1 or more.");
        var files = FileTools.Matching(context);
        var deleted = new JsonArray();
        foreach (var old in files.Skip(keep))
        {
            old.Delete();
            deleted.Add(old.Name);
            context.Log($"Deleted '{old.Name}' (written {old.LastWriteTime:yyyy-MM-dd HH:mm}).");
        }
        var kept = new JsonArray([.. files.Take(keep).Select(f => (JsonNode)f.Name)]);
        return Task.FromResult<StepResult>(new StepResult.Completed(
            new JsonObject { ["kept"] = kept, ["deleted"] = deleted }, $"Kept {kept.Count}, deleted {deleted.Count}"));
    }
}

public sealed class ExportToFileStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "data.export",
        DisplayName = "Export to file",
        Category = FileTools.Category,
        Description = "Saves the content of one of the project's environments to a file: a backup of a database, "
                      + "for example. Only kinds of environment that can be exported work here.",
        Output = "The file that was written. " + FileTools.FileOutput,
        Fields =
        [
            StepFields.Environment("What to export."),
            new()
            {
                Key = "to", Label = "To", Required = true, Placeholder = "backups/site/incoming/{name}-{date}{ext}",
                Help = "The file to write, inside the server's file area. End with / for {name}{ext}. {name} is the "
                       + "environment's name, {ext} the ending this kind of export has, {date} today (2026-12-24), "
                       + "{month} 2026-12, {year} 2026, {time} 0215.",
            },
            FileTools.Overwrite(),
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var name = new string([.. context.Deployments.EnvironmentName(environment).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')]);
        var destination = FileTools.DestinationFor(context, name, context.Deployments.ExportExtension(environment), DateTime.Now);
        var path = FileTools.Relative(context, destination);
        if (File.Exists(destination) && !context.Config.GetBool("overwrite"))
            throw new StepFailedException($"'{path}' already exists. Turn on 'Replace an existing file' to overwrite it.");

        // Written under another name first, so a half-written export is never mistaken for a finished one.
        var partial = destination + ".partial";
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Delete(partial);
        try
        {
            await context.Deployments.ExportAsync(environment, partial, ct);
            File.Move(partial, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(partial); } catch (IOException) { }
        }
        var size = FileTools.Size(new FileInfo(destination).Length);
        context.Log($"Wrote '{path}' ({size}).");
        return new StepResult.Completed(context.Files.Describe(destination), $"{path} ({size})");
    }
}

public sealed class DownloadNewFilesStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "data.download-new",
        DisplayName = "Download new files",
        Category = FileTools.Category,
        Description = "Copies the files an environment holds (a storage account, for example) into a folder, "
                      + "skipping those already there unchanged. Nothing is ever deleted from the folder, so it "
                      + "also keeps files that were later removed at the source.",
        Output = "What happened: ${name.count} and ${name.unchanged}, and ${name.downloaded} (the paths; the first 200 when there are more).",
        Fields =
        [
            StepFields.Environment("Where the files are."),
            FileTools.Folder("Where to put them; the source's own folders are kept below it."),
        ],
    };

    private const int Parallelism = 8, LoggedFiles = 40, ListedFiles = 200;

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var folder = context.Config.RequireString("folder").Replace('\\', '/').Trim().TrimEnd('/');
        context.Files.Resolve(folder);

        var files = await context.Deployments.ListFilesAsync(environment, ct);
        var fetched = new System.Collections.Concurrent.ConcurrentBag<string>();
        long bytes = 0;
        int unchanged = 0, skipped = 0, logged = 0;

        // Several at a time: a source with thousands of small files is otherwise mostly waiting.
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct }, async (file, token) =>
        {
            string destination;
            try
            {
                destination = context.Files.Resolve($"{folder}/{file.Path}");
            }
            catch (StepFailedException)
            {
                // A name that would land outside the folder (or is not a usable file name here) is left alone.
                context.Log($"Skipped '{file.Path}': its name cannot be used as a path here.");
                Interlocked.Increment(ref skipped);
                return;
            }

            var existing = new FileInfo(destination);
            if (existing.Exists && existing.Length == file.Size
                && (file.ModifiedUtc is not { } modified || Math.Abs((existing.LastWriteTimeUtc - modified).TotalSeconds) < 2))
            {
                Interlocked.Increment(ref unchanged);
                return;
            }

            // Its own temporary name, so two runs at once cannot write into each other's file.
            var partial = $"{destination}.{Guid.NewGuid():N}.partial";
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            try
            {
                await using (var source = await context.Deployments.OpenFileAsync(environment, file, token))
                await using (var target = File.Create(partial))
                {
                    await source.CopyToAsync(target, token);
                }
                if (file.ModifiedUtc is { } written) File.SetLastWriteTimeUtc(partial, written);
                File.Move(partial, destination, overwrite: true);
            }
            finally
            {
                try { File.Delete(partial); } catch (IOException) { }
            }
            Interlocked.Add(ref bytes, file.Size);
            fetched.Add(file.Path);
            // The first files by name, then totals: thousands of lines would bury everything else in the log.
            var line = Interlocked.Increment(ref logged);
            if (line <= LoggedFiles) context.Log($"{(existing.Exists ? "Updated" : "Downloaded")} '{file.Path}' ({FileTools.Size(file.Size)}).");
            else if (line % 500 == 0) context.Log($"{line} files downloaded so far.");
        });

        var downloaded = new JsonArray([.. fetched.Order(StringComparer.Ordinal).Take(ListedFiles).Select(f => (JsonNode)f)]);
        var summary = $"Downloaded {fetched.Count} ({FileTools.Size(bytes)}), already had {unchanged}" + (skipped > 0 ? $", skipped {skipped}" : "");
        context.Log(summary + ".");
        return new StepResult.Completed(
            new JsonObject { ["downloaded"] = downloaded, ["count"] = fetched.Count, ["unchanged"] = unchanged, ["skipped"] = skipped }, summary);
    }
}
