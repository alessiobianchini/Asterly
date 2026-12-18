using System.Text.Json;
using System.Text.Json.Serialization;

namespace Asterly.Api.Plugins;

public sealed record ToolRefusalResult(string Message)
{
    public const string ResultKind = "tool_refusal";

    [JsonPropertyName("toolResultKind")]
    public string ToolResultKind => ResultKind;

    public static ToolRefusalResult? FromFunctionResult(object? result)
    {
        if (result is ToolRefusalResult refusal)
        {
            return refusal;
        }

        if (result is not JsonElement { ValueKind: JsonValueKind.Object } json
            || !json.TryGetProperty("toolResultKind", out var kind)
            || kind.ValueKind != JsonValueKind.String
            || !string.Equals(kind.GetString(), ResultKind, StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var property in json.EnumerateObject())
        {
            if (string.Equals(property.Name, nameof(Message), StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.ValueKind == JsonValueKind.String
                    ? new ToolRefusalResult(property.Value.GetString() ?? string.Empty)
                    : null;
            }
        }

        return null;
    }
}
