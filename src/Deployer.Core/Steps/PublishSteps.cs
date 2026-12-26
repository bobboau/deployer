using System.Text.Json;
using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core.Steps;

public sealed class ListPublishVersionsStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "publish.list-versions",
        DisplayName = "Fetch the versions a release can get",
        Category = StepFields.Deployment,
        Description = "Asks an environment that builds what it publishes which versions its next release can be given, "
                      + "for a 'Choose from a list' step to offer.",
        Output = "A list of versions. Each has id and label.",
        Fields = [StepFields.Environment("Where the release will be published.")],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var versions = await context.Deployments.ListVersionsAsync(context.Config.RequireEnvironment("environment"), ct);
        var list = new JsonArray([.. versions.Select(v => (JsonNode)new JsonObject
        {
            ["kind"] = "version", ["id"] = v.Id, ["label"] = v.Label, ["status"] = v.Description,
        })]);
        return new StepResult.Completed(list, $"{versions.Count} version{(versions.Count == 1 ? "" : "s")}");
    }
}

public sealed class PublishCommitStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "publish.commit",
        DisplayName = "Build and publish a commit",
        Category = StepFields.Deployment,
        Description = "Has an environment build the chosen item's commit and publish the result itself. Deployer "
                      + "downloads nothing and never holds what is built; it says which commit, and passes on a "
                      + "secret typed for this run if the environment needs one to sign.",
        Fields =
        [
            StepFields.Environment("Where to publish. Only kinds of environment that build what they publish work here."),
            StepFields.Item("What to publish: a merged change, tag or build chosen earlier. Its commit is what gets built."),
            new()
            {
                Key = "version", Label = "Version", Kind = FieldKind.Expression, Placeholder = "${version}",
                Help = "The version chosen from 'Fetch the versions a release can get'. Empty: the environment decides.",
            },
            new()
            {
                Key = "secret", Label = "Secret", Kind = FieldKind.Expression, Placeholder = "${password}",
                Help = "An 'Ask for a secret' step, when the environment needs a signing password. It is passed straight on and never stored.",
            },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var environment = context.Config.RequireEnvironment("environment");
        var item = context.Config.RequireItem("item");
        if (string.IsNullOrWhiteSpace(item.CommitSha))
            throw new StepFailedException($"'{item.Label}' names no commit, so there is nothing to build.");
        var version = context.Config.GetValue("version") switch
        {
            JsonObject chosen when chosen["id"] is JsonValue id => id.ToString(),
            JsonValue text when text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Trim().Length > 0 => text.GetValue<string>().Trim(),
            null => null,
            _ => throw new StepFailedException("'Version' must refer to a version chosen earlier in the run."),
        };
        var secret = context.Config.GetValue("secret") is { } reference ? context.Secrets.Reveal(reference) : null;

        var message = await context.Deployments.PublishAsync(environment, new PublishRequest(item, version, secret), ct);
        return new StepResult.Completed(
            new JsonObject { ["message"] = message, ["commitSha"] = item.CommitSha },
            message ?? $"Published to {context.Deployments.EnvironmentName(environment)}");
    }
}
