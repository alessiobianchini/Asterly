using System.Text.Json;

namespace Asterly.Api.Endpoints;

internal static class JsonBindingHelpers
{
    public static bool TryNormalizeStringArrayJson(
        string? raw,
        string fieldName,
        out string normalizedJson,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalizedJson = "[]";
            error = null;
            return true;
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(raw);
            if (items is null)
            {
                normalizedJson = "[]";
                error = $"{fieldName} must be a JSON array of strings.";
                return false;
            }

            var distinct = items
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            normalizedJson = JsonSerializer.Serialize(distinct);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            normalizedJson = "[]";
            error = $"{fieldName} must be a valid JSON array of strings.";
            return false;
        }
    }

    public static bool IsValidJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
