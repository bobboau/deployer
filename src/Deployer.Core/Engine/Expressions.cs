using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Deployer.Abstractions;

namespace Deployer.Core.Engine;

/// <summary>
/// The one way steps read each other's output: <c>${stepName}</c> or <c>${stepName.property.0.other}</c>,
/// resolved against the run's variables (a JSON object keyed by step name). Deliberately not a
/// programming language. If a step needs logic, write a step type.
/// </summary>
public static partial class Expressions
{
    [GeneratedRegex(@"\$\{\s*([^}]*?)\s*\}")]
    private static partial Regex Reference();

    /// <summary>The step names a value refers to.</summary>
    public static IEnumerable<string> ReferencedSteps(string? template) =>
        template is null ? [] : Reference().Matches(template).Select(m => m.Groups[1].Value.Split('.')[0]);

    /// <summary>
    /// A value that is exactly one reference yields a copy of the referenced JSON node (object, array, ...).
    /// Anything else yields text, with each reference replaced by its value. Blank yields null.
    /// </summary>
    public static JsonNode? Evaluate(string? template, JsonObject variables)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        var trimmed = template.Trim();
        var match = Reference().Match(trimmed);
        if (match.Success && match.Length == trimmed.Length)
            return Resolve(match.Groups[1].Value, variables)?.DeepClone();
        return JsonValue.Create(Reference().Replace(trimmed, m => ToText(Resolve(m.Groups[1].Value, variables))));
    }

    /// <summary>True when the value is exactly one reference and nothing else.</summary>
    public static bool IsOneReference(string? template)
    {
        var trimmed = template?.Trim() ?? "";
        var match = Reference().Match(trimmed);
        return match.Success && match.Length == trimmed.Length;
    }

    /// <summary>
    /// What a value that must be exactly one reference refers to, for a decision that must not be made on a
    /// slip of the pen. Unlike <see cref="Evaluate"/>, a path that leads nowhere (a property the step's output
    /// does not have, an item past the end of a list) fails. Only a step that had no output at all (it was
    /// skipped) yields nothing, whatever the path says of it.
    /// </summary>
    public static JsonNode? EvaluateReference(string? template, JsonObject variables)
    {
        if (!IsOneReference(template))
            throw new StepFailedException($"'{template?.Trim()}' must be one reference to an earlier step's result, such as ${{status.0.pending}}.");
        var path = Reference().Match(template!).Groups[1].Value;
        var parts = path.Split('.');
        if (!variables.TryGetPropertyValue(parts[0], out var node))
            throw new StepFailedException($"'${{{path}}}' refers to '{parts[0]}', but no earlier step with that name has run.");
        if (node is null) return null;

        foreach (var part in parts.Skip(1))
        {
            node = node switch
            {
                JsonObject o when o.TryGetPropertyValue(part, out var child) => child,
                JsonArray a when int.TryParse(part, out var i) && i >= 0 && i < a.Count => a[i],
                JsonArray a when int.TryParse(part, out _) =>
                    throw new StepFailedException($"'${{{path}}}' asks for item {part} of a list that has {a.Count}."),
                _ => throw new StepFailedException($"'${{{path}}}' leads nowhere: there is no '{part}' in what '{parts[0]}' produced."),
            };
            if (node is null && part != parts[^1])
                throw new StepFailedException($"'${{{path}}}' leads nowhere: '{part}' is empty in what '{parts[0]}' produced.");
        }
        return node?.DeepClone();
    }

    public static string? EvaluateText(string? template, JsonObject variables)
    {
        var text = ToText(Evaluate(template, variables));
        return text.Length == 0 ? null : text;
    }

    private static JsonNode? Resolve(string path, JsonObject variables)
    {
        var parts = path.Split('.');
        if (!variables.TryGetPropertyValue(parts[0], out var node))
            throw new StepFailedException($"'${{{path}}}' refers to '{parts[0]}', but no earlier step with that name has run.");

        foreach (var part in parts.Skip(1))
        {
            node = node switch
            {
                JsonObject o => o.TryGetPropertyValue(part, out var child) ? child : null,
                JsonArray a when int.TryParse(part, out var i) && i >= 0 && i < a.Count => a[i],
                _ => null,
            };
        }
        return node;
    }

    private static string ToText(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => node.ToJsonString(),
    };
}
