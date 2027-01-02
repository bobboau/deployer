using System.Text.Json;
using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core.Steps;

/// <summary>
/// Gives every step type one more setting, "Only when": a reference to something an earlier step produced.
/// When it is filled in and that value is empty, zero or false, the step is skipped; it then has no output.
/// A reference that leads nowhere (a misspelt column) fails the run instead: skipping must be an answer an
/// earlier step gave, never the result of a mistake. Referring to a step that was itself skipped skips.
/// This is how an operation takes a shorter path ("nothing to change in the database: only deploy") without
/// the engine or the expressions learning about conditions. The decision itself is always an earlier step's
/// result, so the logic stays in step types. The registry wraps each registered step in one of these.
/// </summary>
internal sealed class ConditionalStep(IOperationStep inner) : IOperationStep
{
    public const string Key = "onlyWhen";

    public static readonly FieldDescriptor Field = new()
    {
        Key = Key, Label = "Only when", Kind = FieldKind.Expression, Placeholder = "${status.0.pending}",
        Help = "Leave empty to always run this step. Otherwise a reference to an earlier step's result: the step "
               + "is skipped when that is empty, 0 or false, and then has no output. The run fails if the reference "
               + "leads nowhere (a column the result does not have). A step that depends on a skipped step is skipped too.",
    };

    public StepTypeDescriptor Descriptor { get; } = inner.Descriptor with { Fields = [.. inner.Descriptor.Fields, Field] };

    public Task<StepResult> ExecuteAsync(IStepContext context, CancellationToken ct)
    {
        if (!context.Config.Has(Key) || IsTrue(context.Config.GetReference(Key))) return inner.ExecuteAsync(context, ct);
        context.Log("Skipped: the value 'Only when' refers to is empty, 0 or false.");
        return Task.FromResult<StepResult>(new StepResult.Completed(Summary: "Skipped"));
    }

    public Task<IReadOnlyList<FieldOption>> LookupAsync(IStepLookupContext context, string fieldKey, CancellationToken ct) =>
        inner.LookupAsync(context, fieldKey, ct);

    public static bool IsTrue(JsonNode? value) => value switch
    {
        null => false,
        JsonArray array => array.Count > 0,
        JsonObject item => item.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetValue<decimal>(out var number) ? number != 0 : v.ToString() != "0",
            _ => v.ToString().Trim() is { Length: > 0 } text
                 && !text.Equals("false", StringComparison.OrdinalIgnoreCase) && text != "0"
                 && !text.Equals("no", StringComparison.OrdinalIgnoreCase),
        },
        _ => true,
    };
}
