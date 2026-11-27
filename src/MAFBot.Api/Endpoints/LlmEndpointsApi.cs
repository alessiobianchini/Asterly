using System.Net.Http.Headers;
using System.Text.Json;
using MAFBot.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for OpenAI-compatible LLM endpoint profiles and model discovery.
/// </summary>
public static class LlmEndpointsApi
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapLlmEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/endpoints");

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

            var endpoint = new LlmEndpoint
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                BaseUrl = request.BaseUrl.Trim(),
                ApiKey = request.ApiKey ?? string.Empty,
                ModelId = string.IsNullOrWhiteSpace(request.ModelId) ? "default" : request.ModelId.Trim(),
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
            endpoint.BaseUrl = request.BaseUrl.Trim();
            if (request.ApiKey is not null)
            {
                endpoint.ApiKey = request.ApiKey;
            }
            if (!string.IsNullOrWhiteSpace(request.ModelId))
            {
                endpoint.ModelId = request.ModelId.Trim();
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

            var modelsUrl = $"{endpoint.BaseUrl.TrimEnd('/')}/models";
            if (!Uri.TryCreate(modelsUrl, UriKind.Absolute, out var requestUri) ||
                (requestUri.Scheme != Uri.UriSchemeHttp && requestUri.Scheme != Uri.UriSchemeHttps))
            {
                return Results.BadRequest(new { error = "Endpoint BaseUrl must be a valid HTTP or HTTPS URL." });
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            if (!string.IsNullOrWhiteSpace(endpoint.ApiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
            }

            HttpResponseMessage response;
            try
            {
                var client = httpClientFactory.CreateClient();
                response = await client.SendAsync(request, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                return Results.Problem(
                    title: "Model discovery failed",
                    detail: $"Could not reach '{modelsUrl}': {ex.Message}",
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
                    var payload = await response.Content.ReadFromJsonAsync<OpenAiModelsPayload>(JsonOptions, ct);
                    var models = payload?.Data?
                        .Select(m => m.Id)
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Select(m => m!)
                        .Distinct(StringComparer.Ordinal)
                        .ToList() ?? [];

                    return Results.Ok(new DiscoverModelsResponse(models));
                }
                catch (JsonException ex)
                {
                    return Results.Problem(
                        title: "Invalid model discovery response",
                        detail: $"Could not parse JSON model list from '{modelsUrl}': {ex.Message}",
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

    private static LlmEndpointResponse ToResponse(LlmEndpoint endpoint) => new(
        endpoint.Id,
        endpoint.Name,
        endpoint.BaseUrl,
        !string.IsNullOrWhiteSpace(endpoint.ApiKey),
        endpoint.ModelId,
        endpoint.IsDefault,
        endpoint.CreatedAt);

    public sealed record LlmEndpointUpsertRequest(
        string Name,
        string BaseUrl,
        string? ApiKey,
        string? ModelId,
        bool? IsDefault);

    public sealed record LlmEndpointResponse(
        Guid Id,
        string Name,
        string BaseUrl,
        bool HasApiKey,
        string ModelId,
        bool IsDefault,
        DateTimeOffset CreatedAt);

    public sealed record DiscoverModelsResponse(IReadOnlyList<string> Models);

    private sealed record OpenAiModelsPayload(IReadOnlyList<OpenAiModelItem>? Data);

    private sealed record OpenAiModelItem(string? Id);
}
