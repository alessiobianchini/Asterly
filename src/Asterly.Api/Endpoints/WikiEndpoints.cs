using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Asterly.Api.Wiki;

namespace Asterly.Api.Endpoints;

public static class WikiEndpoints
{
    public static IEndpointRouteBuilder MapWikiEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/wiki", async (IWikiService wiki, CancellationToken ct) =>
        {
            var pages = await wiki.ListPagesAsync(ct);
            var recent = pages
                .Where(page => page.LastOpenedAt.HasValue)
                .OrderByDescending(page => page.LastOpenedAt)
                .Take(10)
                .ToArray();
            return Results.Ok(new { pages, recent });
        });

        routes.MapGet("/api/wiki/page", async (string path, IWikiService wiki, CancellationToken ct) =>
            await ExecuteAsync(async () =>
            {
                var page = await wiki.GetPageAsync(path, ct);
                return page is null ? Results.NotFound(new { error = "Wiki page not found." }) : Results.Ok(page);
            }));

        routes.MapPost("/api/wiki/pages", async (CreateWikiPageRequest request, IWikiService wiki, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
            await ExecuteAsync(async () =>
            {
                var page = await wiki.CreatePageAsync(request.Path, request.Title, request.Content, ct);
                AddMutationAudit(db, httpContext, "wiki.created", page.Path, "created");
                await db.SaveChangesAsync(ct);
                return Results.Created($"/api/wiki/page?path={Uri.EscapeDataString(page.Path)}", page);
            }));

        routes.MapPut("/api/wiki/page", async (string path, UpdateWikiPageRequest request, IWikiService wiki, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
            await ExecuteAsync(async () =>
            {
                var page = await wiki.UpdatePageAsync(path, request.Title, request.Content, ct);
                if (page is null)
                {
                    return Results.NotFound(new { error = "Wiki page not found." });
                }

                AddMutationAudit(db, httpContext, "wiki.updated", page.Path, "updated");
                await db.SaveChangesAsync(ct);
                return Results.Ok(page);
            }));

        routes.MapGet("/api/wiki/search", async (string? q, IWikiService wiki, CancellationToken ct) =>
            await ExecuteAsync(async () => Results.Ok(await wiki.SearchAsync(q ?? string.Empty, ct))));

        routes.MapGet("/api/wiki/suggest", async (string? q, IWikiService wiki, CancellationToken ct) =>
            await ExecuteAsync(async () => Results.Ok(await wiki.SuggestAsync(q ?? string.Empty, ct))));

        routes.MapGet("/api/wiki/backlinks", async (string path, IWikiService wiki, CancellationToken ct) =>
            await ExecuteAsync(async () => Results.Ok(await wiki.GetBacklinksAsync(path, ct))));

        routes.MapPost("/api/wiki/rename", async (WikiRenameRequest request, IWikiService wiki, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
            await ExecuteAsync(async () =>
            {
                var result = await wiki.RenamePageAsync(request.OldPath, request.NewPath, request.NewTitle, ct);
                if (result is null)
                {
                    return Results.NotFound(new { error = "Wiki page not found." });
                }

                AddMutationAudit(db, httpContext, "wiki.renamed", result.Page.Path, "renamed");
                await db.SaveChangesAsync(ct);
                return Results.Ok(result);
            }));

        routes.MapDelete("/api/wiki/page", async (string path, bool? confirm, IWikiService wiki, AsterlyDbContext db, HttpContext httpContext, CancellationToken ct) =>
        {
            if (confirm != true)
            {
                return Results.BadRequest(new { error = "Confirm page deletion with confirm=true." });
            }

            return await ExecuteAsync(async () =>
            {
                var existing = await wiki.GetPageAsync(path, ct);
                var backlinks = await wiki.DeletePageAsync(path, ct);
                if (backlinks is null)
                {
                    return Results.NotFound(new { error = "Wiki page not found." });
                }

                AddMutationAudit(db, httpContext, "wiki.deleted", existing?.Path ?? path, "deleted");
                await db.SaveChangesAsync(ct);
                return Results.Ok(new { orphanedBacklinks = backlinks });
            });
        });

        return routes;
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (WikiValidationException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (WikiConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }

    private static void AddMutationAudit(
        AsterlyDbContext db,
        HttpContext httpContext,
        string action,
        string path,
        string outcome)
    {
        db.AuditEntries.Add(AuditLog.Create(
            action,
            roomId: null,
            botName: null,
            target: SecretRedactor.Redact(path),
            outcome,
            detail: string.Empty,
            clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
    }

    public sealed record CreateWikiPageRequest(string? Path, string? Title, string? Content);
    public sealed record UpdateWikiPageRequest(string? Title, string? Content);
    public sealed record WikiRenameRequest(string? OldPath, string? NewPath, string? NewTitle);
}
