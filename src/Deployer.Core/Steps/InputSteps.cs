using System.Text.Json;
using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core.Steps;

internal static class InputFields
{
    /// <summary>What the button that answers a prompt says. It should name what pressing it causes.</summary>
    public static FieldDescriptor Button(string placeholder) => new()
    {
        Key = "button", Label = "Button text", Placeholder = placeholder,
        Help = "What the button says. Name what happens next (\"Publish to Dev\"), so nobody presses it thinking there is another step. Empty: \"Continue\".",
    };

    public static string? ButtonText(IStepContext context) =>
        context.Config.GetString("button") is { } text && text.Trim().Length > 0 ? text.Trim() : null;
}

public sealed class SelectStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "input.select",
        DisplayName = "Choose from a list",
        Category = StepFields.Input,
        Description = "Pauses the run and shows a dropdown filled from an earlier step's list. The run continues when the user chooses.",
        Output = "The chosen item, with all of its properties.",
        Fields =
        [
            new() { Key = "label", Label = "Prompt", Required = true, Placeholder = "Build to deploy" },
            new()
            {
                Key = "items", Label = "Items", Kind = FieldKind.Expression, Required = true, Placeholder = "${builds}",
                Help = "The list to choose from: the output of a fetch step.",
            },
            InputFields.Button("Deploy"),
        ],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        if (context.Config.GetValue("items") is not JsonArray items)
            throw new StepFailedException("'Items' must refer to a list, such as the output of a fetch step.");
        if (items.Count == 0)
            throw new StepFailedException("There is nothing to choose from: the list is empty.");

        var options = items.Select((node, index) => Option(node, index)).ToList();

        if (context.Input is { } chosen)
        {
            var index = options.FindIndex(o => o.Value == chosen);
            if (index >= 0)
                return Task.FromResult<StepResult>(new StepResult.Completed(items[index]?.DeepClone(), options[index].Label));
            context.Log("That choice is not in the list any more. Choose again.");
        }

        return Task.FromResult<StepResult>(new StepResult.AwaitInput(new PendingInput
        {
            Kind = InputKind.Select,
            Label = context.Config.RequireString("label"),
            Options = options,
            SubmitLabel = InputFields.ButtonText(context),
        }));
    }

    private static InputOption Option(JsonNode? node, int index)
    {
        if (node is not JsonObject item)
            return new InputOption(index.ToString(), node?.ToString() ?? "(empty)");

        var id = Text(item, "id") is { } itemId ? $"{Text(item, "kind")}:{itemId}" : index.ToString();
        var label = Text(item, "label") ?? id;
        var details = new[]
        {
            Text(item, "branch"),
            Text(item, "commitSha") is { Length: > 7 } sha ? sha[..7] : Text(item, "commitSha"),
            Text(item, "status"),
            DateTime.TryParse(Text(item, "createdAt"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                ? at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm") + " UTC" : null,
        };
        var description = string.Join(" · ", details.Where(d => !string.IsNullOrEmpty(d)));
        return new InputOption(id, label, description.Length == 0 ? null : description);
    }

    private static string? Text(JsonObject item, string property) =>
        item.TryGetPropertyValue(property, out var value) && value is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>()
            : null;
}

public sealed class ConfirmStep : IOperationStep
{
    public const string Yes = "yes";

    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "input.confirm",
        DisplayName = "Ask for confirmation",
        Category = StepFields.Input,
        Description = "Pauses the run until the user confirms. Cancelling the run is the way to decline.",
        Fields =
        [
            new()
            {
                Key = "message", Label = "Message", Kind = FieldKind.Multiline, Required = true,
                Placeholder = "Deploy ${build.label} to production?",
            },
            InputFields.Button("Deploy to production"),
        ],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct) =>
        Task.FromResult<StepResult>(context.Input == Yes
            ? new StepResult.Completed(Summary: "Confirmed")
            : new StepResult.AwaitInput(new PendingInput
            {
                Kind = InputKind.Confirm,
                Label = "Confirmation needed",
                Message = context.Config.RequireString("message"),
                SubmitLabel = InputFields.ButtonText(context),
            }));
}

public sealed class SecretStep : IOperationStep
{
    public StepTypeDescriptor Descriptor { get; } = new()
    {
        Key = "input.secret",
        DisplayName = "Ask for a secret",
        Category = StepFields.Input,
        Description = "Pauses the run and asks for something secret, such as a signing password, in a password box. "
                      + "What is typed is kept in the server's memory until the run ends: it is not stored, logged or shown, and a later step that needs it refers to this step.",
        Output = "A reference to the secret, for a later step that needs it. The secret itself cannot be read or displayed.",
        Fields =
        [
            new() { Key = "label", Label = "Prompt", Required = true, Placeholder = "Signing password" },
            new()
            {
                Key = "message", Label = "Message", Kind = FieldKind.Multiline,
                Placeholder = "This signs ${change.label}.", Help = "Shown above the box: say what the secret will be used for.",
            },
            InputFields.Button("Sign and publish"),
        ],
    };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct) =>
        Task.FromResult<StepResult>(!string.IsNullOrEmpty(context.Input)
            ? new StepResult.Completed(context.Secrets.Keep(context.Input), "Entered")
            : new StepResult.AwaitInput(new PendingInput
            {
                Kind = InputKind.Secret,
                Label = context.Config.RequireString("label"),
                Message = context.Config.GetString("message"),
                SubmitLabel = InputFields.ButtonText(context),
            }));
}
