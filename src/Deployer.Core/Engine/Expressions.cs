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
