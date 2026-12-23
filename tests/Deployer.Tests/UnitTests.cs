using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Core.Engine;

namespace Deployer.Tests;

public class ExpressionTests
{
    private static readonly JsonObject Variables = JsonNode.Parse(
        """{ "build": { "label": "Build 7", "commitSha": "abc", "artifacts": [ { "name": "app.zip" } ] }, "builds": [ { "id": "1" } ] }""")!.AsObject();

    [Fact]
    public void A_lone_reference_yields_the_referenced_value_itself()
    {
        Assert.IsType<JsonArray>(Expressions.Evaluate("${builds}", Variables));
        Assert.Equal("Build 7", Expressions.Evaluate(" ${ build.label } ", Variables)!.GetValue<string>());
    }

    [Fact]
    public void References_inside_text_are_interpolated()
    {
        Assert.Equal("Deploy Build 7 (abc)?", Expressions.EvaluateText("Deploy ${build.label} (${build.commitSha})?", Variables));
        Assert.Equal("app.zip", Expressions.EvaluateText("${build.artifacts.0.name}", Variables));
    }

    [Fact]
    public void Blank_and_missing_parts_yield_nothing()
    {
        Assert.Null(Expressions.Evaluate("  ", Variables));
        Assert.Null(Expressions.EvaluateText("${build.nope.deeper}", Variables));
    }

    [Fact]
    public void An_unknown_step_is_an_error_that_names_it()
    {
        var error = Assert.Throws<StepFailedException>(() => Expressions.Evaluate("${release.tag}", Variables));
        Assert.Contains("'release'", error.Message);
    }
}

public class ArtifactSelectionTests
{
    private static SourceItem Item(params string[] names) => new()
    {
        Kind = SourceItemKinds.Build, Id = "1", Label = "Build 1",
        Artifacts = [.. names.Select(n => new SourceArtifact(n, n, "fake"))],
    };

    [Fact]
    public void The_only_artifact_is_chosen_without_a_pattern() =>
        Assert.Equal("app.zip", ArtifactTools.Select(Item("app.zip"), null).Name);

    [Fact]
    public void A_wildcard_pattern_chooses_among_several() =>
        Assert.Equal("web-1.2.zip", ArtifactTools.Select(Item("web-1.2.zip", "docs.zip"), "web-*.zip").Name);

    [Theory]
    [InlineData(null)]
    [InlineData("*.zip")]
    [InlineData("nothing")]
    public void An_ambiguous_or_unmatched_choice_is_an_error(string? pattern) =>
        Assert.Throws<StepFailedException>(() => ArtifactTools.Select(Item("a.zip", "b.zip"), pattern));

    [Fact]
    public void An_item_without_artifacts_cannot_be_deployed() =>
        Assert.Throws<StepFailedException>(() => ArtifactTools.Select(Item(), null));
}
