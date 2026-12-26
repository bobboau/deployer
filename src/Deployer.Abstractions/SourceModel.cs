namespace Deployer.Abstractions;

/// <summary>
/// Something a source provider can list: a release, a build, a tag or a merged change. One provider-neutral shape, so
/// operation steps (select, deploy, gate) work the same whatever produced the item.
/// </summary>
public sealed record SourceItem
{
    /// <summary>One of <see cref="SourceItemKinds"/>.</summary>
    public required string Kind { get; init; }
    /// <summary>The provider's id for the item. Kind + Id identifies it within a project.</summary>
    public required string Id { get; init; }
    public required string Label { get; init; }
    /// <summary>Tag name, build number or similar.</summary>
    public string? Version { get; init; }
    public string? CommitSha { get; init; }
    public string? Branch { get; init; }
    public string? Status { get; init; }
    public DateTime? CreatedAt { get; init; }
    public string? Url { get; init; }
    public IReadOnlyList<SourceArtifact> Artifacts { get; init; } = [];
    /// <summary>Anything provider-specific worth showing or referencing from a step expression.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();
}

public static class SourceItemKinds
{
    public const string Release = "release";
    public const string Build = "build";
    public const string Tag = "tag";
    /// <summary>A change that was reviewed and merged (a pull request or merge request, as hosts call it).</summary>
    public const string Merge = "merge";
}

/// <summary>A downloadable file attached to a <see cref="SourceItem"/>.</summary>
/// <param name="Kind">Opaque to everyone but the provider that produced it; tells it how to download.</param>
public sealed record SourceArtifact(string Id, string Name, string Kind, long? SizeBytes = null);

public sealed record SourceQuery
{
    public int Limit { get; init; } = 30;
    public string? Branch { get; init; }
    /// <summary>Only items built from this commit. This is how "builds of a release" is expressed.</summary>
    public string? CommitSha { get; init; }
    public bool OnlySuccessful { get; init; }
    public bool IncludePrereleases { get; init; } = true;
}
