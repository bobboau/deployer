using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core.Steps;

// Built-in step types. They are written against Deployer.Abstractions only, exactly like a step
// contributed by a provider module would be: no database, no knowledge of any particular provider.

internal static class StepFields
{
    public const string Source = "Source";
    public const string Input = "Input";
    public const string Deployment = "Deployment";

    public static readonly FieldDescriptor Limit = new()
    {
        Key = "limit", Label = "Maximum items", Kind = FieldKind.Number, Default = "30",
    };

    public static FieldDescriptor Environment(string help) => new()
    {
        Key = "environment", Label = "Environment", Kind = FieldKind.Environment, Required = true, Help = help,
    };

    public static FieldDescriptor Item(string help) => new()
    {
        Key = "item", Label = "Item", Kind = FieldKind.Expression, Required = true, Placeholder = "${stepName}", Help = help,
    };

    public const string ItemListOutput = "A list of items. Each has kind, id, label, version, commitSha, branch, status, createdAt, url, artifacts and properties.";

    public static StepResult List(IReadOnlyList<SourceItem> items, string noun) =>
        new StepResult.Completed(CoreJson.ToNode(items), $"{items.Count} {noun}{(items.Count == 1 ? "" : "s")}");
}

public sealed class ListReleasesStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "source.list-releases",
        DisplayName = "Fetch releases",
        Category = StepFields.Source,
        Description = "Gets the project's releases from its source repository, newest first.",
        Output = StepFields.ItemListOutput,
        Fields =
        [
            StepFields.Limit,
            new() { Key = "includePrereleases", Label = "Include pre-releases", Kind = FieldKind.Boolean, Default = "true" },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var items = await context.Source.ListReleasesAsync(new SourceQuery
        {
            Limit = context.Config.GetInt("limit", 30),
            IncludePrereleases = context.Config.GetBool("includePrereleases", true),
        }, ct);
        return StepFields.List(items, "release");
    }
}

public sealed class ListBuildsStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "source.list-builds",
        DisplayName = "Fetch builds",
        Category = StepFields.Source,
        Description = "Gets the project's builds and their artifacts, newest first. Set a commit to get the builds of a release or tag.",
        Output = StepFields.ItemListOutput,
        Fields =
        [
            StepFields.Limit,
            new() { Key = "branch", Label = "Branch", Lookup = true, Help = "Only builds of this branch." },
            new()
            {
                Key = "commit", Label = "Commit", Kind = FieldKind.Expression, Placeholder = "${release.commitSha}",
                Help = "Only builds of this commit, e.g. the commit of a selected release.",
            },
            new() { Key = "onlySuccessful", Label = "Only successful builds", Kind = FieldKind.Boolean, Default = "true" },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var items = await context.Source.ListBuildsAsync(new SourceQuery
        {
            Limit = context.Config.GetInt("limit", 30),
            Branch = context.Config.GetString("branch"),
            CommitSha = context.Config.GetString("commit"),
            OnlySuccessful = context.Config.GetBool("onlySuccessful", true),
        }, ct);
        return StepFields.List(items, "build");
    }

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(IStepLookupContext context, string fieldKey, CancellationToken ct) =>
        fieldKey == "branch" ? await context.Source.ListBranchesAsync(ct) : [];
}

public sealed class ListTagsStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "source.list-tags",
        DisplayName = "Fetch tags",
        Category = StepFields.Source,
        Description = "Gets the tags of the project's source repository.",
        Output = StepFields.ItemListOutput,
        Fields = [StepFields.Limit],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct) =>
        StepFields.List(await context.Source.ListTagsAsync(new SourceQuery { Limit = context.Config.GetInt("limit", 30) }, ct), "tag");
}

public sealed class ListMergesStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "source.list-merges",
        DisplayName = "Fetch merged changes",
        Category = StepFields.Source,
        Description = "Gets the changes that were merged in the project's source repository (pull requests or merge requests, as the host calls them), most recently merged first. Each can be deployed: its artifact is the code as it was right after the merge.",
        Output = StepFields.ItemListOutput,
        Fields =
        [
            StepFields.Limit,
            new() { Key = "branch", Label = "Merged into", Lookup = true, Help = "Only changes merged into this branch. Leave blank for any branch." },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var items = await context.Source.ListMergesAsync(new SourceQuery
        {
            Limit = context.Config.GetInt("limit", 30),
            Branch = context.Config.GetString("branch"),
        }, ct);
        return StepFields.List(items, "merged change");
    }

    public async Task<IReadOnlyList<FieldOption>> LookupAsync(IStepLookupContext context, string fieldKey, CancellationToken ct) =>
        fieldKey == "branch" ? await context.Source.ListBranchesAsync(ct) : [];
}
