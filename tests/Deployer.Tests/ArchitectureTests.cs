using System.Text.RegularExpressions;

namespace Deployer.Tests;

/// <summary>
/// Guards the central design rule: concrete code hosts and clouds exist only inside Deployer.Providers.*
/// projects and the one composition file. If this test fails, do not weaken it; move the offending code
/// into a provider project, behind the interfaces in Deployer.Abstractions. See docs/ARCHITECTURE.md.
/// </summary>
public partial class ArchitectureTests
{
    private static readonly string[] NeutralProjects =
    [
        "Deployer.Shared", "Deployer.Abstractions", "Deployer.Data", "Deployer.Data.Sqlite", "Deployer.Data.MySql",
        "Deployer.Core", "Deployer.Server", "Deployer.Client",
    ];

    /// <summary>The single file allowed to name providers: it registers the provider modules with the host.</summary>
    private static readonly string CompositionFile = Path.Combine("Deployer.Server", "ProviderModules.cs");

    [GeneratedRegex(@"github|gitlab|bitbucket|forgejo|gitea|azure|\baws\b|amazon|\bgcp\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProviderNames();

    [Fact]
    public void Provider_neutral_code_never_names_a_provider()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var offences = new List<string>();
        foreach (var project in NeutralProjects)
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(src, project), "*.*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(src, file);
                var parts = relative.Split(Path.DirectorySeparatorChar);
                if (parts.Contains("obj") || parts.Contains("bin") || parts.Contains("Migrations")) continue;
                if (Path.GetExtension(file) is not (".cs" or ".razor" or ".html" or ".css")) continue;
                if (relative == CompositionFile) continue;

                var lines = File.ReadAllLines(file);
                offences.AddRange(lines.Select((line, i) => (line, i))
                    .Where(x => ProviderNames().IsMatch(x.line))
                    .Select(x => $"{relative}:{x.i + 1}: {x.line.Trim()}"));
            }
        }
        Assert.True(offences.Count == 0, "Provider-specific names in provider-neutral code:\n" + string.Join("\n", offences));
    }

    [Fact]
    public void Only_the_host_references_provider_projects()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var offenders = NeutralProjects.Where(p => p != "Deployer.Server")
            .Where(p => File.ReadAllText(Path.Combine(src, p, p + ".csproj")).Contains("Deployer.Providers."));
        Assert.Empty(offenders);
    }

    [Fact]
    public void Provider_projects_depend_only_on_the_abstractions()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        foreach (var project in Directory.EnumerateDirectories(src, "Deployer.Providers.*"))
        {
            var references = Regex.Matches(File.ReadAllText(Directory.EnumerateFiles(project, "*.csproj").Single()),
                    @"ProjectReference Include=""[^""]*?(Deployer\.[A-Za-z.]+)\.csproj""")
                .Select(m => m.Groups[1].Value);
            Assert.Equal(["Deployer.Abstractions"], references);
        }
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Deployer.sln"))) return directory.FullName;
        }
        throw new InvalidOperationException("Deployer.sln was not found above the test output directory.");
    }
}
