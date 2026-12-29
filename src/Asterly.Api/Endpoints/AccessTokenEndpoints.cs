using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Security;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Per-device access tokens (issue 1007, decision 0024). Create, list and revoke are the owner's alone: the middleware
/// refuses a device credential on this prefix, and each handler checks again (default deny). A device label names a
/// device, not a verified person.
/// </summary>
public static class AccessTokenEndpoints
{
    public static IEndpointRouteBuilder MapAccessTokenEndpoints(this IEndpointRouteBuilder routes)
    {
        // Open to every credential: lets the Settings screen tell "owner" from "signed in with a device token".
        routes.MapGet("/api/system/credential", (HttpContext context) =>
        {
            var current = context.RequestServices.GetRequiredService<RequestCredentialAccessor>().Current;
            return Results.Ok(new CredentialResponse(current?.IsOwner == false ? "device" : "owner", current?.DeviceLabel));
        });

        routes.MapGet("/api/system/access-tokens", async (HttpContext context, DeviceTokenStore devices, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (AccessControl.DenyUnlessOwner(context) is { } denied)
            {
                return denied;
            }

            try
            {
                return Results.Ok(new { tokens = await devices.ListAsync(ct) });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggers.CreateLogger(typeof(AccessTokenEndpoints).FullName!).LogError(ex, "The device tokens could not be listed.");
                return Results.Problem("The device tokens could not be read.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        routes.MapPost("/api/system/access-tokens", async (
            CreateAccessTokenRequest? request, HttpContext context, DeviceTokenStore devices, AsterlyDbContext db,
            ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (AccessControl.DenyUnlessOwner(context) is { } denied)
            {
                return denied;
            }

            var logger = loggers.CreateLogger(typeof(AccessTokenEndpoints).FullName!);
            CreatedDeviceToken created;
            try
            {
                created = await devices.CreateAsync(request?.Label, request?.ExpiresAt, ct);
            }
            catch (DeviceTokenException ex)
            {
                return ex.IsConflict
                    ? Results.Conflict(new { error = ex.Message })
                    : Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "A device token could not be created.");
                return Results.Problem("The device token could not be saved.", statusCode: StatusCodes.Status500InternalServerError);
            }

            // The token exists and this response is its only copy, so a failed audit write is logged, not turned into an error.
            var audited = await TryAuditAsync(db, context, logger, AuditLog.Create(
                "auth.device_token_created",
                roomId: null,
                botName: null,
                target: $"device-token:{created.Info.Id}",
                outcome: "created",
                detail: $"Device token '{created.Info.Label}' was created" +
                        (created.Info.ExpiresAt is { } expiry ? $", expires {expiry.UtcDateTime:O}" : ", no expiry") +
                        ". The token value is never logged.",
                clientIp: context.Connection.RemoteIpAddress?.ToString()));

            return Results.Created(
                $"/api/system/access-tokens/{created.Info.Id}",
                new CreatedAccessTokenResponse(created.Info, created.Token, audited));
        });

        routes.MapDelete("/api/system/access-tokens/{id:guid}", async (
            Guid id, HttpContext context, DeviceTokenStore devices, AsterlyDbContext db, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (AccessControl.DenyUnlessOwner(context) is { } denied)
            {
                return denied;
            }

            var logger = loggers.CreateLogger(typeof(AccessTokenEndpoints).FullName!);
            RevokeResult result;
            try
            {
                result = await devices.RevokeAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "A device token was denied but its revocation could not be saved.");
                return Results.Problem(
                    "The token is refused now, but the revocation could not be saved. Revoke it again before restarting Asterly.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            if (result == RevokeResult.NotFound)
            {
                return Results.NotFound(new { error = "Device token not found." });
            }

            if (result == RevokeResult.Revoked)
            {
                await TryAuditAsync(db, context, logger, AuditLog.Create(
                    "auth.device_token_revoked",
                    roomId: null,
                    botName: null,
                    target: $"device-token:{id}",
                    outcome: "removed",
                    detail: "The device token was revoked: its bearer access, browser sessions and open streams ended.",
                    clientIp: context.Connection.RemoteIpAddress?.ToString()));
            }

            return Results.NoContent();
        });

        return routes;
    }

    private static async Task<bool> TryAuditAsync(AsterlyDbContext db, HttpContext context, ILogger logger, AuditEntry entry)
    {
        try
        {
            db.AuditEntries.Add(entry);
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The audit entry for {Action} could not be saved.", entry.Action);
            return false;
        }
    }

    public sealed record CreateAccessTokenRequest(string? Label, DateTimeOffset? ExpiresAt);

    public sealed record CreatedAccessTokenResponse(DeviceTokenInfo Info, string Token, bool AuditRecorded);

    public sealed record CredentialResponse(string Kind, string? Label);
}
