using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Agents.Providers;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for multi-provider LLM endpoint profiles and model discovery.
/// </summary>
public static class LlmEndpointsApi
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Name of the client model discovery sends with. It exists because the default client follows redirects
    /// inside the handler, which is how a configured BaseUrl could reach an internal address (#248); this one
    /// has AllowAutoRedirect turned off so the hops below are the only thing that walks them.
    /// </summary>
    public const string DiscoveryHttpClientName = "llm-model-discovery";

    public static IEndpointRouteBuilder MapLlmEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/endpoints");

        group.MapGet("/providers", () => Results.Ok(LlmProviderCatalog.All));

        group.MapGet("/", async (AsterlyDbContext db, CancellationToken ct) =>
        {
            var endpoints = await db.LlmEndpoints
                .AsNoTracking()
                .OrderByDescending(e => e.IsDefault)
                .ThenBy(e => e.Name)
                .ToListAsync(ct);

            return Results.Ok(endpoints.Select(ToResponse).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, AsterlyDbContext db, CancellationToken ct) =>
        {
            var endpoint = await db.LlmEndpoints.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
            return endpoint is null ? Results.NotFound() : Results.Ok(ToResponse(endpoint));
        });

        group.MapPost("/", async (LlmEndpointUpsertRequest request, AsterlyDbContext db, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
        {
            var validationError = await ValidateEndpointRequestAsync(db, request, existingId: null, ct);
            if (validationError is not null)
            {
                return validationError;
            }

            // Issue 1004: where chat content may be sent is the administrator's decision, checked before anything is stored.
            if (await LlmEndpointPolicy.RefuseAsync(db, configuration, request.BaseUrl, request.Name.Trim(), httpContext, ct) is { } policyRefusal)
            {
                return policyRefusal;
            }

            if (request.IsDefault == true)
            {
                await ClearExistingDefaultsAsync(db, exceptId: null, ct, httpContext);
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
                IsDefault = request.IsDefault ?? false,
                MaxTokensPerRun = request.MaxTokensPerRun is >= 0 ? request.MaxTokensPerRun : null
            };

            db.LlmEndpoints.Add(endpoint);
            // Issue 583: pointing the app at another host or model is a security-relevant change.
            db.AuditEntries.Add(ConfigAudit.Change(
                "endpoint.created", endpoint.Name,
                before: new Dictionary<string, string?>(),
                after: ConfigAudit.Snapshot(endpoint),
                httpContext, outcome: "created"));
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/endpoints/{endpoint.Id}", ToResponse(endpoint));
        });

        group.MapPut("/{id:guid}", async (Guid id, LlmEndpointUpsertRequest request, AsterlyDbContext db, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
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

            if (await LlmEndpointPolicy.RefuseAsync(db, configuration, request.BaseUrl, request.Name.Trim(), httpContext, ct) is { } policyRefusal)
            {
                return policyRefusal;
            }

            if (request.IsDefault == true)
            {
                await ClearExistingDefaultsAsync(db, exceptId: id, ct, httpContext);
            }

            var beforeEndpoint = ConfigAudit.Snapshot(endpoint);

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
            if (request.MaxTokensPerRun.HasValue)
            {
                // -1 resets to inherit the global budget; 0 is unlimited; omitted keeps the stored value.
                endpoint.MaxTokensPerRun = request.MaxTokensPerRun >= 0 ? request.MaxTokensPerRun : null;
            }

            db.AuditEntries.Add(ConfigAudit.Change(
                "endpoint.updated", endpoint.Name, beforeEndpoint, ConfigAudit.Snapshot(endpoint), httpContext));
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(endpoint));
        });

        group.MapDelete("/{id:guid}", async (Guid id, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
        {
            var endpoint = await db.LlmEndpoints.FirstOrDefaultAsync(e => e.Id == id, ct);
            if (endpoint is null)
            {
                return Results.NotFound();
            }

            var removedEndpoint = ConfigAudit.Snapshot(endpoint);
            var removedEndpointName = endpoint.Name;

            db.LlmEndpoints.Remove(endpoint);
            db.AuditEntries.Add(ConfigAudit.Removed("endpoint.deleted", removedEndpointName, removedEndpoint, httpContext));
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/{id:guid}/discover-models", async (
            Guid id,
            AsterlyDbContext db,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            HttpContext httpContext,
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

            // A row saved before the policy existed is refused here too, before a request is built (issue 1004).
            if (await LlmEndpointPolicy.RefuseAsync(db, configuration, endpoint.BaseUrl, endpoint.Name, httpContext, ct) is { } policyRefusal)
            {
                return policyRefusal;
            }

            using var request = BuildDiscoveryRequest(endpoint);
            var configuredHost = baseUri.Host;

            HttpResponseMessage response;
            try
            {
                var client = httpClientFactory.CreateClient(DiscoveryHttpClientName);
                var (firstResponse, refusal) = await FollowRedirectsSafelyAsync(
                    client, request, configuredHost, configuration, ct);
                if (refusal is not null)
                {
                    return Results.BadRequest(new { error = refusal });
                }

                response = firstResponse!;

                if (endpoint.Provider == LlmProviderKind.AzureOpenAI &&
                    response.StatusCode == HttpStatusCode.NotFound)
                {
                    response.Dispose();
                    using var fallbackRequest = BuildAzureModelsFallbackRequest(endpoint);
                    var (fallbackResponse, fallbackRefusal) = await FollowRedirectsSafelyAsync(
                        client, fallbackRequest, configuredHost, configuration, ct);
                    if (fallbackRefusal is not null)
                    {
                        return Results.BadRequest(new { error = fallbackRefusal });
                    }

                    response = fallbackResponse!;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                // Deliberately no URL and no ex.Message: this body is readable by whoever can reach the
                // settings API, and a redirect chain can point it at an internal address (#248).
                return Results.Problem(
                    title: "Model discovery failed",
                    detail: "Could not reach the configured endpoint.",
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
                catch (JsonException)
                {
                    return Results.Problem(
                        title: "Invalid model discovery response",
                        detail: "The configured endpoint did not return a JSON model list.",
                        statusCode: StatusCodes.Status502BadGateway);
                }
            }
        });

        return routes;
    }

    private static async Task<IResult?> ValidateEndpointRequestAsync(
        AsterlyDbContext db,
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

        if (request.MaxTokensPerRun is < -1)
        {
            return Results.BadRequest(new { error = "MaxTokensPerRun must be -1 (inherit), 0 (unlimited) or a positive number." });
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

    private static async Task ClearExistingDefaultsAsync(AsterlyDbContext db, Guid? exceptId, CancellationToken ct, HttpContext httpContext)
    {
        var currentDefaults = await db.LlmEndpoints
            .Where(e => e.IsDefault && (exceptId == null || e.Id != exceptId.Value))
            .ToListAsync(ct);

        foreach (var existing in currentDefaults)
        {
            // Issue 583 F1: demoting another endpoint is a change to that row, so it needs its own entry;
            // without it the log cannot answer "which endpoint silently stopped being the default".
            var before = ConfigAudit.Snapshot(existing);
            existing.IsDefault = false;
            db.AuditEntries.Add(ConfigAudit.Change(
                "endpoint.updated", existing.Name,
                before: before,
                after: ConfigAudit.Snapshot(existing),
                httpContext, outcome: "demoted_default"));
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

    /// <summary>
    /// Sends a discovery request and walks any 3xx chain here instead of inside the handler, so a hop the
    /// operator never configured gets vetted before anything connects to it (#248). The BaseUrl they typed is
    /// trusted on purpose - a local Ollama or LM Studio is a supported configuration - and the endpoint
    /// credentials stop travelling as soon as the chain leaves that host.
    /// </summary>
    private static async Task<(HttpResponseMessage? Response, string? Refusal)> FollowRedirectsSafelyAsync(
        HttpClient client,
        HttpRequestMessage start,
        string configuredHost,
        IConfiguration configuration,
        CancellationToken ct)
    {
        // The caller owns `start`; every hop request created here is owned by this method and disposed below.
        HttpRequestMessage? owned = null;
        try
        {
            var current = start;
            for (var hop = 0; hop <= SafeWebFetch.MaxRedirects; hop++)
            {
                var response = await client.SendAsync(current, ct).ConfigureAwait(false);
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    return (response, null);
                }

                using (response)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                    {
                        return (null, "Model discovery was redirected to a non-HTTP address, which is refused.");
                    }

                    // Issue 1004: a redirect may not carry discovery to a host the allowlist does not name.
                    var hopDecision = LlmEndpointPolicy.EvaluateUri(configuration, next);
                    if (!hopDecision.Allowed)
                    {
                        return (null, hopDecision.Refusal);
                    }

                    if (WebSearchPluginProvider.IsPrivateOrLoopbackHost(next))
                    {
                        return (null, SafeWebFetch.BlockedMessage);
                    }

                    owned?.Dispose();
                    current = owned = CloneForRedirect(current, next, sameHost: string.Equals(
                        next.Host, configuredHost, StringComparison.OrdinalIgnoreCase));
                }
            }

            return (null, "Model discovery was redirected too many times.");
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static HttpRequestMessage CloneForRedirect(
        HttpRequestMessage from,
        Uri target,
        bool sameHost)
    {
        var clone = new HttpRequestMessage(from.Method, target);
        // Credentials stay on the host the operator configured: a redirect to a different host must not
        // carry the endpoint API key to whoever answers there.
        if (sameHost)
        {
            foreach (var header in from.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return clone;
    }

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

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
        SecretProtector.IsUnreadable(endpoint.ApiKey),
        endpoint.MaxTokensPerRun);

    public sealed record LlmEndpointUpsertRequest(
        string Name,
        string BaseUrl,
        string? ApiKey,
        string? ModelId,
        bool? IsDefault,
        LlmProviderKind? Provider = null,
        string? ApiVersion = null,
        long? MaxTokensPerRun = null);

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
        bool SecretUnreadable = false,
        long? MaxTokensPerRun = null);

    public sealed record DiscoverModelsResponse(IReadOnlyList<string> Models);

    private sealed record OpenAiModelsPayload(IReadOnlyList<OpenAiModelItem>? Data);

    private sealed record OpenAiModelItem(string? Id);

    private sealed record GeminiModelsPayload(IReadOnlyList<GeminiModelItem>? Models);

    private sealed record GeminiModelItem(string? Name, IReadOnlyList<string>? SupportedGenerationMethods);

    private sealed record OllamaTagsPayload(IReadOnlyList<OllamaModelItem>? Models);

    private sealed record OllamaModelItem(string? Name);
}
