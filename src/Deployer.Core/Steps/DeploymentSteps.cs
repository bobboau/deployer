using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core.Steps;

public sealed class DeployArtifactStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "deploy.artifact",
        DisplayName = "Deploy to environment",
        Category = StepFields.Deployment,
        Description = "Downloads an artifact of a release or build and deploys it to one of the project's environments.",
        Output = "The item that was deployed.",
        Fields =
        [
            StepFields.Environment("Where to deploy."),
            StepFields.Item("The release or build to deploy, usually the output of a selection step."),
            new()
            {
                Key = "artifact", Label = "Artifact name", Placeholder = "webapp-*.zip",
                Help = "Which of the item's artifacts to deploy; * is a wildcard. Leave blank when there is only one.",
            },
            new()
            {
                Key = "unwrap", Label = "Unwrap inner archive", Kind = FieldKind.Boolean,
                Help = "When the artifact is a zip containing exactly one zip, deploy the inner one.",
            },
            new()
            {
                Key = "standIn", Label = "Stand-in", Kind = FieldKind.Boolean,
                Help = "For something that only takes the place of the real thing for a while, such as a maintenance page. "
                       + "It is deployed and shown as what is there until something else is deployed, but the item "
                       + "does not count as deployed to this environment.",
            },
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var item = context.Config.RequireItem("item");
        var environment = context.Config.RequireEnvironment("environment");
        await context.Deployments.DeployAsync(new DeployRequest
        {
            EnvironmentId = environment,
            Item = item,
            ArtifactPattern = context.Config.GetString("artifact"),
            UnwrapInnerArchive = context.Config.GetBool("unwrap"),
            StandIn = context.Config.GetBool("standIn"),
        }, ct);
        return new StepResult.Completed(CoreJson.ToNode(item), $"{item.Label} → {context.Deployments.EnvironmentName(environment)}");
    }
}

public sealed class RequireDeployedStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "deploy.require-deployed",
        DisplayName = "Require earlier deployment",
        Category = StepFields.Deployment,
        Description = "Stops the run unless the item has already been deployed successfully to the given environment. Put it before a deployment to make one environment a gate for another.",
        Fields =
        [
            StepFields.Environment("The environment the item must already have been deployed to."),
            StepFields.Item("The release or build to check."),
        ],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        var item = context.Config.RequireItem("item");
        var environment = context.Config.RequireEnvironment("environment");
        var name = context.Deployments.EnvironmentName(environment);
        if (!await context.Deployments.HasSucceededAsync(environment, item, ct))
            throw new StepFailedException($"'{item.Label}' has not been deployed successfully to '{name}' yet.");
        return new StepResult.Completed(Summary: $"Deployed to {name}");
    }
}

public sealed class ListDeployedStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "deploy.list-deployed",
        DisplayName = "Fetch what was deployed",
        Category = StepFields.Deployment,
        Description = "Lists the items that were deployed successfully to an environment, most recent first. Use it to offer only what has passed through an earlier environment.",
        Output = StepFields.ItemListOutput,
        Fields = [StepFields.Environment("The environment whose deployment history to read."), StepFields.Limit],
    };

    public async Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct) =>
        StepFields.List(
            await context.Deployments.ListDeployedAsync(context.Config.RequireEnvironment("environment"), context.Config.GetInt("limit", 30), ct),
            "item");
}
