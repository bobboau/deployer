using System.IO.Compression;
using System.Text.RegularExpressions;
using Deployer.Abstractions;

namespace Deployer.Core.Engine;

public static class ArtifactTools
{
    /// <summary>Chooses the artifact to deploy: the one matching the pattern, or the only one there is.</summary>
    public static SourceArtifact Select(SourceItem item, string? pattern)
    {
        if (item.Artifacts.Count == 0)
            throw new StepFailedException($"'{item.Label}' has no artifacts to deploy.");

        var names = string.Join(", ", item.Artifacts.Select(a => a.Name));
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return item.Artifacts.Count == 1
                ? item.Artifacts[0]
                : throw new StepFailedException($"'{item.Label}' has several artifacts ({names}). Set the step's artifact name to choose one.");
        }

        var regex = new Regex("^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase);
        var matches = item.Artifacts.Where(a => regex.IsMatch(a.Name)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new StepFailedException($"No artifact of '{item.Label}' matches '{pattern}'. It has: {names}."),
            _ => throw new StepFailedException($"'{pattern}' matches several artifacts of '{item.Label}': {string.Join(", ", matches.Select(a => a.Name))}."),
        };
    }

    /// <summary>
    /// Some build systems wrap every artifact in an archive of their own. When the file is a zip holding
    /// exactly one zip, extracts the inner one next to it and returns its path; otherwise returns the input.
    /// </summary>
    public static string UnwrapInnerArchive(string path, Action<string> log)
    {
        string? innerPath = null;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var files = zip.Entries.Where(e => e.Length > 0 || !e.FullName.EndsWith('/')).ToList();
            if (files.Count == 1 && files[0].Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                innerPath = path + ".inner.zip";
                files[0].ExtractToFile(innerPath, overwrite: true);
                log($"Unwrapped inner archive {files[0].Name}.");
            }
        }
        catch (InvalidDataException)
        {
            log("The artifact is not a zip archive; deploying it as it is.");
        }
        return innerPath ?? path;
    }
}
