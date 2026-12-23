using System.Text.Json;
using System.Text.Json.Nodes;

namespace Deployer.Core;

/// <summary>The JSON conventions for everything Core stores: camelCase properties, dictionary keys untouched.</summary>
public static class CoreJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Read<T>(string? json) where T : new() =>
        string.IsNullOrWhiteSpace(json) ? new T() : JsonSerializer.Deserialize<T>(json, Options) ?? new T();

    public static Dictionary<string, string?> ReadConfig(string? json) => Read<Dictionary<string, string?>>(json);

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options);
}
