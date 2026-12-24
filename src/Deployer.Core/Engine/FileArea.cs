using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Microsoft.Extensions.Options;

namespace Deployer.Core.Engine;

public sealed class FileAreaOptions
{
    /// <summary>The folder steps may use. Empty: a "files" folder in the server's working directory.</summary>
    public string? Root { get; set; }
}

/// <summary>
/// The one folder steps may read and write. Whoever can edit an operation chooses the paths its steps use,
/// so those paths are confined here: no absolute paths, no "..", no links that lead out.
/// </summary>
public sealed class FileArea(IOptions<FileAreaOptions> options) : IFileAccess
{
    public string Root { get; } = Path.GetFullPath(
        string.IsNullOrWhiteSpace(options.Value.Root) ? Path.Combine(Directory.GetCurrentDirectory(), "files") : options.Value.Root);

    public string Resolve(string path)
    {
        var relative = path.Replace('\\', '/').Trim();
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/').Contains(".."))
            throw new StepFailedException($"'{path}' is not a path inside the server's file area. Write it like backups/site/file.zip.");

        var full = Path.GetFullPath(Path.Combine(Root, relative));
        if (!IsInside(full)) throw new StepFailedException($"'{path}' is outside the server's file area.");

        // A link placed inside the area must not lead out of it either.
        for (FileSystemInfo? at = new FileInfo(full); at is not null && at.FullName.Length > Root.Length; at = Parent(at))
        {
            if (at.LinkTarget is not null)
                throw new StepFailedException($"'{path}' goes through a link, which the file area does not allow.");
        }
        return full;
    }

    public JsonNode Describe(string fullPath)
    {
        var file = new FileInfo(fullPath);
        return new JsonObject
        {
            ["path"] = Path.GetRelativePath(Root, file.FullName).Replace('\\', '/'),
            ["name"] = file.Name,
            ["size"] = file.Exists ? file.Length : 0,
            ["modified"] = file.Exists ? file.LastWriteTimeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ") : null,
        };
    }

    private bool IsInside(string full) =>
        full.StartsWith(Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static FileSystemInfo? Parent(FileSystemInfo item) =>
        Path.GetDirectoryName(item.FullName) is { } parent ? new DirectoryInfo(parent) : null;
}
