using System.Text.Json;
using System.Text.Json.Nodes;
using Deployer.Abstractions;

namespace Deployer.Core.Engine;

internal sealed class StepConfig(IReadOnlyDictionary<string, string?> raw, JsonObject variables) : IStepConfig
{
    public bool Has(string key) => !string.IsNullOrWhiteSpace(raw.GetValueOrDefault(key));

    public string? GetString(string key) => Expressions.EvaluateText(raw.GetValueOrDefault(key), variables);

    public string RequireString(string key) =>
        GetString(key) ?? throw new StepFailedException($"'{key}' has no value.");

    public bool GetBool(string key, bool fallback = false) =>
        bool.TryParse(GetString(key), out var value) ? value : fallback;

    public int GetInt(string key, int fallback) =>
        int.TryParse(GetString(key), out var value) ? value : fallback;

    public JsonNode? GetReference(string key) => Expressions.EvaluateReference(raw.GetValueOrDefault(key), variables);

    public JsonNode? GetValue(string key) => Expressions.Evaluate(raw.GetValueOrDefault(key), variables);

    public SourceItem RequireItem(string key)
    {
        var node = GetValue(key);
        try
        {
            if (node is JsonObject && node.Deserialize<SourceItem>(CoreJson.Options) is { } item) return item;
        }
        catch (JsonException)
        {
            // Falls through to the message below.
        }
        throw new StepFailedException(
            $"'{key}' ({raw.GetValueOrDefault(key)}) must refer to a single release, build or tag, such as the output of a selection step.");
    }

    public string RequireFile(string key)
    {
        var path = GetValue(key) is JsonObject file && file["path"] is JsonValue value ? value.ToString() : GetString(key);
        return string.IsNullOrWhiteSpace(path)
            ? throw new StepFailedException($"'{key}' does not name a file.")
            : path.Trim();
    }

    public Guid RequireEnvironment(string key) =>
        Guid.TryParse(GetString(key), out var id) ? id : throw new StepFailedException($"'{key}' does not name an environment.");
}
