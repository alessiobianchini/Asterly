using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Agents.Providers;

internal static class ProviderHttpHelpers
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string NormalizeBaseUrl(string baseUrl, params string[] stripSuffixes)
    {
        var clean = baseUrl.Trim().TrimEnd('/');
        foreach (var suffix in stripSuffixes)
        {
            if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^suffix.Length].TrimEnd('/');
            }
        }
        return clean;
    }

    public static async IAsyncEnumerable<string> ReadSseDataLinesAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var data = line["data:".Length..].Trim();
                if (!string.IsNullOrEmpty(data))
                {
                    yield return data;
                }
            }
        }
    }

    public static async IAsyncEnumerable<string> ReadNdjsonLinesAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                yield return line.Trim();
            }
        }
    }

    public static IDictionary<string, object?>? ParseToolArguments(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new Dictionary<string, object?>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(rawJson, JsonOptions)
                ?? new Dictionary<string, object?>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }

    public static IDictionary<string, object?>? JsonElementToDictionary(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, object?>();
        }

        return JsonSerializer.Deserialize<Dictionary<string, object?>>(element.GetRawText(), JsonOptions)
            ?? new Dictionary<string, object?>();
    }

    public static string SerializeToolResult(object? result) => result switch
    {
        null => string.Empty,
        string s => s,
        JsonElement el => el.ValueKind == JsonValueKind.String ? el.GetString() ?? string.Empty : el.GetRawText(),
        _ => JsonSerializer.Serialize(result, JsonOptions)
    };

    public static string ExtractText(AiChatMessage message) =>
        string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));

    public static JsonElement GetSchemaOrDefault(AIFunctionDeclaration fn)
    {
        if (fn.JsonSchema.ValueKind == JsonValueKind.Object)
        {
            return fn.JsonSchema;
        }

        using var doc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        return doc.RootElement.Clone();
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, string providerName, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        var detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body;
        var ex = new HttpRequestException(
            $"{providerName} request failed with HTTP {(int)response.StatusCode}: {detail}",
            inner: null,
            statusCode: response.StatusCode);
        if (Orchestration.LlmResilience.RetryAfter(response) is { } retryAfter)
        {
            ex.Data[Orchestration.LlmResilience.RetryAfterDataKey] = retryAfter;
        }

        throw ex;
    }
}
