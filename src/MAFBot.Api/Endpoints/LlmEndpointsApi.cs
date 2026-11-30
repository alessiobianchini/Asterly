using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MAFBot.Api.Agents;
using MAFBot.Api.Agents.Providers;
using MAFBot.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for multi-provider LLM endpoint profiles and model discovery.
/// </summary>
public static class LlmEndpointsApi
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapLlmEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/endpoints");

        group.MapGet("/providers", () => Results.Ok(LlmProviderCatalog.All));

        group.MapGet("/", async (MafBotDbContext db, CancellationToken ct) =>
        {
            var endpoints = await db.LlmEndpoints
                .AsNoTracking()
                .OrderByDescending(e => e.IsDefault)
                .ThenBy(e => e.Name)
                .ToListAsync(ct);

            return Results.Ok(endpoints.Select(ToResponse).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, MafBotDbContext db, CancellationToken ct) =>
        {
            var endpoint = await db.LlmEndpoints.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
            return endpoint is null ? Results.NotFound() : Results.Ok(ToResponse(endpoint));
        });

        group.MapPost("/", async (LlmEndpointUpsertRequest request, MafBotDbContext db, CancellationToken ct) =>
        {
            var validationError = await ValidateEndpointRequestAsync(db, request, existingId: null, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            if (request.IsDefault == true)
            {
                await ClearExistingDefaultsAsync(db, exceptId: null, ct);
            }

            var provider = request.Provider ?? LlmProviderKind.OpenAiCompatible;
            var apiVersion = NormalizeApiVersion(provider, request.ApiVersion);

            var endpoint = new LlmEndpoint
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Provider = provider,
                BaseUrl = request.BaseUrl.Trim(),
                ApiKey = request.ApiKey ?? string.Empty,
                ModelId = string.IsNullOrWhiteSpace(request.ModelId) ? "default" : request.ModelId.Trim(),
                ApiVersion = apiVersion,
                IsDefault = request.IsDefault ?? false
            };

            db.LlmEndpoints.Add(endpoint);
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/endpoints/{endpoint.Id}", ToResponse(endpoint));
        });

        group.MapPut("/{id:guid}", async (Guid id, LlmEndpointUpsertRequest request, MafBotDbContext db, CancellationToken ct) =>
        {
            var endpoint = await db.LlmEndpoints.FirstOrDefaultAsync(e => e.Id == id, ct);
            if (endpoint is null)
            {
                return Results.NotFound();
            }

            var validationError = await ValidateEndpointRequestAsync(db, request, existingId: id, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            if (request.IsDefault == true)
            {
                await ClearExistingDefaultsAsync(db, exceptId: id, ct);
            }

            endpoint.Name = request.Name.Trim();
            if (request.Provider.HasValue)
            {
                endpoint.Provider = request.Provider.Value;
            }
            endpoint.BaseUrl = request.BaseUrl.Trim();
            if (request.ApiKey is not null)
            {
                endpoint.ApiKey = request.ApiKey;
            }
            if (!string.IsNullOrWhiteSpace(request.ModelId))
            {
                endpoint.ModelId = request.ModelId.Trim();
            }
            if (request.ApiVersion is not null || request.Provider.HasValue)
            {
                endpoint.ApiVersion = NormalizeApiVersion(endpoint.Provider, request.ApiVersion ?? endpoint.ApiVersion);
            }
            if (request.IsDefault.HasValue)
            {
                endpoint.IsDefault = request.IsDefault.Value;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(endpoint));
        });

        group.MapDelete("/{id:guid}", async (Guid id, MafBotDbContext db, CancellationToken ct) =>
        {
            var endpoint = await db.LlmEndpoints.FirstOrDefaultAsync(e => e.Id == id, ct);
            if (endpoint is null)
            {
                return Results.NotFound();
            }

            db.LlmEndpoints.Remove(endpoint);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/{id:guid}/discover-models", async (
            Guid id,
            MafBotDbContext db,
            IHttpClientFactory httpClientFactory,
            CancellationToken ct) =>
        {
            var endpoint = await db.LlmEndpoints.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
            if (endpoint is null)
            {
                return Results.NotFound();
            }

            if (!Uri.TryCreate(endpoint.BaseUrl.Trim(), UriKind.Absolute, out var baseUri) ||
                (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            {
                return Results.BadRequest(new { error = "Endpoint BaseUrl must be a valid HTTP or HTTPS URL." });
            }

            using var request = BuildDiscoveryRequest(endpoint);
            var discoveryUrl = request.RequestUri!.ToString();

            HttpResponseMessage response;
            try
            {
                var client = httpClientFactory.CreateClient();
                response = await client.SendAsync(request, ct);

                if (endpoint.Provider == LlmProviderKind.AzureOpenAI &&
                    response.StatusCode == HttpStatusCode.NotFound)
                {
                    response.Dispose();
                    using var fallbackRequest = BuildAzureModelsFallbackRequest(endpoint);
                    discoveryUrl = fallbackRequest.RequestUri!.ToString();
                    response = await client.SendAsync(fallbackRequest, ct);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return Results.Problem(
                    title: "Model discovery failed",
                    detail: $"Could not reach '{discoveryUrl}': {ex.Message}",
                    statusCode: StatusCodes.Status502BadGateway);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    return Results.Problem(
                        title: "Model discovery failed",
                        detail: $"Upstream endpoint returned HTTP {(int)response.StatusCode}.",
                        statusCode: StatusCodes.Status502BadGateway);
                }

                try
                {
                    var models = await ParseDiscoveredModelsAsync(endpoint.Provider, response.Content, ct);
                    return Results.Ok(new DiscoverModelsResponse(models));
                }
                catch (JsonException ex)
                {
                    return Results.Problem(
                        title: "Invalid model discovery response",
                        detail: $"Could not parse JSON model list from '{discoveryUrl}': {ex.Message}",
                        statusCode: StatusCodes.Status502BadGateway);
                }
            }
        });

        return routes;
    }

    private static async Task<IResult?> ValidateEndpointRequestAsync(
        MafBotDbContext db,
        LlmEndpointUpsertRequest request,
        Guid? existingId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = "Endpoint name is required." });
        }

        if (string.IsNullOrWhiteSpace(request.BaseUrl) ||
            !Uri.TryCreate(request.BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Results.BadRequest(new { error = "BaseUrl must be a valid HTTP or HTTPS URL." });
        }

        var normalizedName = request.Name.Trim().ToLowerInvariant();
        var duplicateExists = await db.LlmEndpoints.AnyAsync(
            e => (existingId == null || e.Id != existingId.Value) && e.Name.ToLower() == normalizedName,
            ct);

        if (duplicateExists)
        {
            return Results.Conflict(new { error = $"An LLM endpoint named '{request.Name.Trim()}' already exists." });
        }

        return null;
    }

    private static async Task ClearExistingDefaultsAsync(MafBotDbContext db, Guid? exceptId, CancellationToken ct)
    {
        var currentDefaults = await db.LlmEndpoints
            .Where(e => e.IsDefault && (exceptId == null || e.Id != exceptId.Value))
            .ToListAsync(ct);

        foreach (var existing in currentDefaults)
        {
            existing.IsDefault = false;
        }
    }

    private static string? NormalizeApiVersion(LlmProviderKind provider, string? apiVersion)
    {
        if (provider != LlmProviderKind.AzureOpenAI)
        {
            return string.IsNullOrWhiteSpace(apiVersion) ? null : apiVersion.Trim();
        }

        return string.IsNullOrWhiteSpace(apiVersion)
            ? LlmProviderCatalog.GetDescriptor(LlmProviderKind.AzureOpenAI).DefaultApiVersion
            : apiVersion.Trim();
    }

    private static HttpRequestMessage BuildDiscoveryRequest(LlmEndpoint endpoint)
    {
        var apiKey = SecretProtector.Readable(endpoint.ApiKey);
        switch (endpoint.Provider)
        {
            case LlmProviderKind.AzureOpenAI:
            {
                var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(endpoint.BaseUrl, "/openai");
                var version = NormalizeApiVersion(LlmProviderKind.AzureOpenAI, endpoint.ApiVersion) ?? "2024-10-21";
                var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/openai/deployments?api-version={Uri.EscapeDataString(version)}");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.TryAddWithoutValidation("api-key", apiKey);
                }
                return req;
            }
            case LlmProviderKind.Anthropic:
            {
                var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(endpoint.BaseUrl, "/v1");
                var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/v1/models");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                }
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                return req;
            }
            case LlmProviderKind.GoogleGemini:
            {
                var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(endpoint.BaseUrl, "/v1beta");
                var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/v1beta/models");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                }
                return req;
            }
            case LlmProviderKind.Ollama:
            {
                var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(endpoint.BaseUrl, "/api", "/v1");
                var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/api/tags");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                return req;
            }
            default:
            {
                var cleanBase = endpoint.BaseUrl.Trim().TrimEnd('/');
                var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/models");
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                return req;
            }
        }
    }

    private static HttpRequestMessage BuildAzureModelsFallbackRequest(LlmEndpoint endpoint)
    {
        var apiKey = SecretProtector.Readable(endpoint.ApiKey);
        var cleanBase = ProviderHttpHelpers.NormalizeBaseUrl(endpoint.BaseUrl, "/openai");
        var version = NormalizeApiVersion(LlmProviderKind.AzureOpenAI, endpoint.ApiVersion) ?? "2024-10-21";
        var req = new HttpRequestMessage(HttpMethod.Get, $"{cleanBase}/openai/models?api-version={Uri.EscapeDataString(version)}");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.TryAddWithoutValidation("api-key", apiKey);
        }
        return req;
    }

    private static async Task<List<string>> ParseDiscoveredModelsAsync(
        LlmProviderKind provider,
        HttpContent content,
        CancellationToken ct)
    {
        switch (provider)
        {
            case LlmProviderKind.GoogleGemini:
            {
                var payload = await content.ReadFromJsonAsync<GeminiModelsPayload>(JsonOptions, ct);
                return payload?.Models?
                    .Where(m => !string.IsNullOrWhiteSpace(m.Name) &&
                                (m.SupportedGenerationMethods is null ||
                                 m.SupportedGenerationMethods.Contains("generateContent", StringComparer.OrdinalIgnoreCase)))
                    .Select(m => m.Name!.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                        ? m.Name["models/".Length..]
                        : m.Name!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList() ?? [];
            }
            case LlmProviderKind.Ollama:
            {
                var payload = await content.ReadFromJsonAsync<OllamaTagsPayload>(JsonOptions, ct);
                return payload?.Models?
                    .Select(m => m.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList() ?? [];
            }
            default:
            {
                var payload = await content.ReadFromJsonAsync<OpenAiModelsPayload>(JsonOptions, ct);
                return payload?.Data?
                    .Select(m => m.Id)
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Select(m => m!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList() ?? [];
            }
        }
    }

    private static LlmEndpointResponse ToResponse(LlmEndpoint endpoint) => new(
        endpoint.Id,
        endpoint.Name,
        endpoint.Provider,
        endpoint.BaseUrl,
        !string.IsNullOrWhiteSpace(SecretProtector.Readable(endpoint.ApiKey)),
        endpoint.ModelId,
        endpoint.ApiVersion,
        endpoint.IsDefault,
        endpoint.CreatedAt,
        SecretProtector.IsUnreadable(endpoint.ApiKey));

    public sealed record LlmEndpointUpsertRequest(
        string Name,
        string BaseUrl,
        string? ApiKey,
        string? ModelId,
        bool? IsDefault,
        LlmProviderKind? Provider = null,
        string? ApiVersion = null);

    public sealed record LlmEndpointResponse(
        Guid Id,
        string Name,
        LlmProviderKind Provider,
        string BaseUrl,
        bool HasApiKey,
        string ModelId,
        string? ApiVersion,
        bool IsDefault,
        DateTimeOffset CreatedAt,
        bool SecretUnreadable = false);

    public sealed record DiscoverModelsResponse(IReadOnlyList<string> Models);

    private sealed record OpenAiModelsPayload(IReadOnlyList<OpenAiModelItem>? Data);

    private sealed record OpenAiModelItem(string? Id);

    private sealed record GeminiModelsPayload(IReadOnlyList<GeminiModelItem>? Models);

    private sealed record GeminiModelItem(string? Name, IReadOnlyList<string>? SupportedGenerationMethods);

    private sealed record OllamaTagsPayload(IReadOnlyList<OllamaModelItem>? Models);

    private sealed record OllamaModelItem(string? Name);
}
