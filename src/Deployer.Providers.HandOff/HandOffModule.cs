using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Deployer.Abstractions;
using Deployer.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Deployer.Providers.HandOff;

/// <summary>
/// Installing on the server Deployer itself runs on, without Deployer having any rights there. A hand-off
/// folder is a pair of folders: Deployer puts a package and a request in <c>incoming</c>, a receiver that the
/// server's administrator installed (deploy/handoff in the repository) does the privileged part (unpack as
/// the right account, restart the service, undo it if the service does not come back) and answers in
/// <c>done</c>. What a hand-off installs, where and as whom is fixed on the server, in a file only root can
/// change; Deployer supplies only the package.
/// </summary>
public static class HandOffModule
{
    public static IServiceCollection AddHandOffProviders(this IServiceCollection services)
    {
        services.AddSingleton<IHostingProvider, HandOffHostingProvider>();
        services.AddSingleton<IDeploymentProvider, HandOffFolderProvider>();
        return services;
    }
}

internal static partial class HandOffFolders
{
    public const string Root = "root";
    public const string DefaultRoot = "/var/lib/deployer-handoff";

    public static string RootOf(ProviderContext connection)
    {
        var root = connection.Get(Root) ?? DefaultRoot;
        if (!Path.IsPathFullyQualified(root)) throw new ProviderException("The hand-off root must be a full path.");
        return root;
    }

    public static string Folder(ProviderContext connection, string name)
    {
        if (!ValidName().IsMatch(name))
            throw new ProviderException("A hand-off folder's name is letters, digits, dots, dashes and underscores only.");
        return Path.Combine(RootOf(connection), name);
    }

    /// <summary>The hand-off folders that exist under the root: the ones with an incoming folder.</summary>
    public static IReadOnlyList<string> Names(ProviderContext connection)
    {
        var root = RootOf(connection);
        if (!Directory.Exists(root)) return [];
        return [.. Directory.EnumerateDirectories(root)
            .Where(d => Directory.Exists(Path.Combine(d, "incoming")))
            .Select(d => Path.GetFileName(d)!)
            .Where(n => ValidName().IsMatch(n))
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex ValidName();
}

public sealed class HandOffHostingProvider : IHostingProvider
{
    public const string Key = "server-handoff";

    public ProviderDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "This server (hand-off folders)",
        Description = "Installs on the server Deployer runs on, by handing packages to receivers the server's "
                      + "administrator set up. Deployer needs no rights of its own and no credential.",
        AllowsAnonymous = true,
        Fields =
        [
            new()
            {
                Key = HandOffFolders.Root, Label = "Hand-off root folder", Placeholder = HandOffFolders.DefaultRoot,
                Help = $"The folder the hand-off folders are in. Leave blank for {HandOffFolders.DefaultRoot}.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> config) =>
        string.IsNullOrWhiteSpace(config.GetValueOrDefault(HandOffFolders.Root)) ? HandOffFolders.DefaultRoot : config[HandOffFolders.Root]!.Trim();

    public Task<ProviderTestResult> TestAsync(ProviderContext connection, CancellationToken ct)
    {
        var root = HandOffFolders.RootOf(connection);
        if (!Directory.Exists(root))
            return Task.FromResult(new ProviderTestResult(false, $"There is no folder {root} on this server."));
        var names = HandOffFolders.Names(connection);
        return Task.FromResult(new ProviderTestResult(true, names.Count == 0
            ? $"{root} exists, with no hand-off folders in it yet."
            : $"{root} has {names.Count} hand-off folder{(names.Count == 1 ? "" : "s")}: {string.Join(", ", names)}."));
    }

    public Task<IReadOnlyList<FieldOption>> LookupAsync(ProviderContext connection, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>([]);
}

public sealed class HandOffFolderProvider : IDeploymentProvider
{
    public const string Key = "handoff-folder";
    private const string Name = "name", Timeout = "timeout";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public TargetTypeDescriptor Descriptor { get; } = new()
    {
        Key = Key,
        DisplayName = "Hand-off folder",
        HostingProviderKey = HandOffHostingProvider.Key,
        Description = "A receiver on this server that installs what it is handed: it unpacks the package where "
                      + "it was set up to, restarts the service, and puts the previous version back if the service "
                      + "does not come up.",
        Fields =
        [
            new()
            {
                Key = Name, Label = "Hand-off folder", Required = true, Lookup = true,
                Help = "The name the receiver was installed under.",
            },
            new()
            {
                Key = Timeout, Label = "Wait at most (minutes)", Kind = FieldKind.Number, Default = "5",
                Help = "How long to wait for the receiver's answer before calling the deployment failed.",
            },
        ],
    };

    public string Summarize(IReadOnlyDictionary<string, string?> target) => target.GetValueOrDefault(Name) ?? "";

    public Task<IReadOnlyList<FieldOption>> LookupAsync(DeploymentContext context, string fieldKey, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FieldOption>>(fieldKey == Name
            ? [.. HandOffFolders.Names(context.Connection).Select(n => new FieldOption(n, n))]
            : []);

    public Task<ProviderTestResult> TestAsync(DeploymentContext context, CancellationToken ct)
    {
        var folder = HandOffFolders.Folder(context.Connection, context.Require(Name));
        var incoming = Path.Combine(folder, "incoming");
        var done = Path.Combine(folder, "done");
        if (!Directory.Exists(incoming) || !Directory.Exists(done))
            return Task.FromResult(new ProviderTestResult(false,
                $"{folder} is not a hand-off folder (it needs an incoming and a done folder). Has the receiver been installed under this name?"));
        try
        {
            var probe = Path.Combine(incoming, $".probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            Directory.EnumerateFileSystemEntries(done).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new ProviderTestResult(false, $"Deployer cannot use {folder}: {ex.Message}"));
        }
        return Task.FromResult(new ProviderTestResult(true,
            $"{folder} is ready: Deployer can hand packages in and read the answers. Whether a receiver is listening shows at the first deployment."));
    }

    public async Task<DeploymentOutcome> DeployAsync(DeploymentContext context, DeploymentPackage package, Action<string> log, CancellationToken ct)
    {
        var name = context.Require(Name);
        var folder = HandOffFolders.Folder(context.Connection, name);
        var incoming = Path.Combine(folder, "incoming");
        var done = Path.Combine(folder, "done");
        if (!Directory.Exists(incoming) || !Directory.Exists(done))
            return new DeploymentOutcome(false, $"{folder} is not a hand-off folder. Has the receiver been installed under this name?");
        var minutes = int.TryParse(context.Get(Timeout), out var m) && m > 0 ? m : 5;

        var id = Guid.NewGuid().ToString("N");
        var file = Path.Combine(incoming, $"{id}.pkg");
        var request = Path.Combine(incoming, $"{id}.json");
        var answer = Path.Combine(done, $"{id}.json");
        try
        {
            File.Copy(package.FilePath, file);
            string hash;
            await using (var stream = File.OpenRead(file))
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));

            // The request appears under its final name in one step, complete: that is what the receiver waits for.
            var partial = Path.Combine(incoming, $"{id}.request.partial");
            await File.WriteAllTextAsync(partial, JsonSerializer.Serialize(new
            {
                id,
                file = $"{id}.pkg",
                sha256 = hash,
                size = new FileInfo(file).Length,
                name = package.Artifact.Name,
                label = package.Item.Label,
                kind = package.Item.Kind,
                version = package.Item.Version,
                commit = package.Item.CommitSha,
                requestedAt = DateTime.UtcNow,
            }, Json), ct);
            File.Move(partial, request);
            log($"Handed '{package.Artifact.Name}' to the receiver of '{name}'; waiting for its answer.");

            var deadline = DateTime.UtcNow.AddMinutes(minutes);
            while (!File.Exists(answer))
            {
                if (DateTime.UtcNow > deadline)
                {
                    var untouched = File.Exists(request);
                    return new DeploymentOutcome(false, untouched
                        ? $"Nothing picked the package up within {minutes} minute{(minutes == 1 ? "" : "s")}. Is the receiver for '{name}' installed and enabled on this server?"
                        : $"The receiver took the package but did not answer within {minutes} minute{(minutes == 1 ? "" : "s")}. Look at its log on the server before trying again.");
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }

            // The receiver writes the answer under a temporary name first, so what is here is whole.
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(answer, ct));
            var root = result.RootElement;
            if (root.TryGetProperty("log", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                foreach (var line in lines.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String)) log(line.GetString()!);
            }
            var ok = root.TryGetProperty("ok", out var flag) && flag.ValueKind == JsonValueKind.True;
            var message = root.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
            return new DeploymentOutcome(ok, message ?? (ok ? null : "The receiver reported a failure without saying why."));
        }
        catch (JsonException)
        {
            return new DeploymentOutcome(false, "The receiver's answer could not be read.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DeploymentOutcome(false, $"Deployer could not use {folder}: {ex.Message}");
        }
        finally
        {
            // Whatever the receiver has not taken is withdrawn, so nothing is installed after the run gave up.
            foreach (var leftover in new[] { request, file, Path.Combine(incoming, $"{id}.request.partial") })
            {
                try { File.Delete(leftover); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
