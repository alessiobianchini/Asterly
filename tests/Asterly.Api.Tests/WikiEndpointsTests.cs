using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Wiki;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public sealed class WikiEndpointsTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Wiki_CreateEditSearchRenameAndDelete_PersistsMarkdownAndRewritesLinks()
    {
        await using var fixture = new WikiApiFixture();
        using var client = fixture.CreateClient();

        var createStart = await client.PostAsJsonAsync("/api/wiki/pages", new
        {
            path = "guides/start",
            title = "Start",
            content = "\nSee [[Next|the next step]], [[Missing]], and `[[Inline example]]`.\n\n```md\n[[Code example]]\n```"
        });
        Assert.Equal(HttpStatusCode.Created, createStart.StatusCode);

        var createNext = await client.PostAsJsonAsync("/api/wiki/pages", new
        {
            path = "guides/next",
            title = "Next",
            content = "Deployment reference."
        });
        Assert.Equal(HttpStatusCode.Created, createNext.StatusCode);

        var startResponse = await client.GetAsync("/api/wiki/page?path=guides%2Fstart");
        var startPage = await startResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.StartsWith("\n", startPage.GetProperty("content").GetString());
        var parsedLinks = startPage.GetProperty("links").EnumerateArray().ToArray();
        Assert.Equal(2, parsedLinks.Length);
        Assert.Equal("the next step", parsedLinks[0].GetProperty("alias").GetString());
        Assert.Equal("guides/next.md", parsedLinks[0].GetProperty("path").GetString());
        Assert.False(parsedLinks[0].GetProperty("isBroken").GetBoolean());
        Assert.True(parsedLinks[1].GetProperty("isBroken").GetBoolean());
        var workspace = await client.GetFromJsonAsync<JsonElement>("/api/wiki", JsonOptions);
        Assert.Contains(workspace.GetProperty("recent").EnumerateArray(),
            recent => recent.GetProperty("path").GetString() == "guides/start.md");

        var chatContext = await fixture.Services.GetRequiredService<IWikiService>()
            .GetChatContextAsync("Please summarize @wiki deployment details", CancellationToken.None);
        Assert.Contains("Deployment reference.", chatContext);
        var chatMessages = GroupChatOrchestrator.BuildMeaiMessages([], "Researcher", [], wikiContext: chatContext);
        Assert.Contains(chatMessages, message => message.Text?.Contains("Deployment reference.", StringComparison.Ordinal) == true);

        var next = await client.GetAsync("/api/wiki/page?path=guides%2Fnext");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var nextPage = await next.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("Next", nextPage.GetProperty("title").GetString());

        var backlinksResponse = await client.GetAsync("/api/wiki/backlinks?path=guides%2Fnext");
        var backlinks = await backlinksResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(HttpStatusCode.OK, backlinksResponse.StatusCode);
        Assert.Equal("Start", backlinks[0].GetProperty("title").GetString());

        var rename = await client.PostAsJsonAsync("/api/wiki/rename", new
        {
            oldPath = "guides/next",
            newPath = "reference/next-up"
        });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        var renameResult = await rename.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Contains("Start", renameResult.GetProperty("rewrittenBacklinks").EnumerateArray()
            .Select(page => page.GetProperty("title").GetString()));

        var titleRename = await client.PostAsJsonAsync("/api/wiki/rename", new
        {
            oldPath = "reference/next-up",
            newPath = "reference/next-up",
            newTitle = "Next Guide"
        });
        Assert.Equal(HttpStatusCode.OK, titleRename.StatusCode);

        var updatedStartResponse = await client.GetAsync("/api/wiki/page?path=guides%2Fstart");
        var updatedStart = await updatedStartResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var content = updatedStart.GetProperty("content").GetString()!;
        Assert.Contains("[[Next Guide|the next step]]", content);
        Assert.Contains("[[Missing]]", content);
        Assert.Contains("`[[Inline example]]`", content);
        Assert.Contains("[[Code example]]", content);

        var search = await client.GetAsync("/api/wiki/search?q=deployment");
        var searchResults = await search.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Contains(searchResults.EnumerateArray(), page => page.GetProperty("title").GetString() == "Next Guide");

        var update = await client.PutAsJsonAsync("/api/wiki/page?path=reference%2Fnext-up", new
        {
            title = "Next Guide",
            content = "Updated content with searchable phrase."
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Contains("title: \"Next Guide\"", await File.ReadAllTextAsync(
            Path.Combine(fixture.WikiRoot, "reference", "next-up.md")));

        var deleteUnconfirmed = await client.DeleteAsync("/api/wiki/page?path=reference%2Fnext-up");
        Assert.Equal(HttpStatusCode.BadRequest, deleteUnconfirmed.StatusCode);

        var delete = await client.DeleteAsync("/api/wiki/page?path=reference%2Fnext-up&confirm=true");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var deleteResult = await delete.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Contains("Start", deleteResult.GetProperty("orphanedBacklinks").EnumerateArray()
            .Select(page => page.GetProperty("title").GetString()));
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/api/wiki/page?path=reference%2Fnext-up")).StatusCode);
    }

    [Fact]
    public async Task Wiki_Rename_RewritesSelfLinksUsingOldTitleAndPath()
    {
        await using var fixture = new WikiApiFixture();
        using var client = fixture.CreateClient();

        var create = await client.PostAsJsonAsync("/api/wiki/pages", new
        {
            path = "guides/start",
            title = "Start",
            content = "See [[Start]] and [[guides/start|this page]]."
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var rename = await client.PostAsJsonAsync("/api/wiki/rename", new
        {
            oldPath = "guides/start",
            newPath = "reference/getting-started",
            newTitle = "Getting Started"
        });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);

        var pageResponse = await client.GetAsync("/api/wiki/page?path=reference%2Fgetting-started");
        var page = await pageResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var content = page.GetProperty("content").GetString();
        Assert.Contains("[[Getting Started]]", content);
        Assert.Contains("[[reference/getting-started|this page]]", content);
        Assert.DoesNotContain("[[Start]]", content);
        Assert.DoesNotContain("[[guides/start|this page]]", content);
    }

    [Fact]
    public async Task Wiki_RejectsPathsOutsideConfiguredRoot()
    {
        await using var fixture = new WikiApiFixture();
        using var client = fixture.CreateClient();

        var create = await client.PostAsJsonAsync("/api/wiki/pages", new
        {
            path = "../outside",
            title = "Outside",
            content = "must not be written"
        });

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.False(File.Exists(Path.Combine(fixture.WikiRoot, "..", "outside.md")));

        var read = await client.GetAsync("/api/wiki/page?path=..%2F..%2Foutside");
        Assert.Equal(HttpStatusCode.BadRequest, read.StatusCode);

        var missingContent = await client.PostAsJsonAsync("/api/wiki/pages", new
        {
            path = "incomplete",
            title = "Incomplete"
        });
        Assert.Equal(HttpStatusCode.BadRequest, missingContent.StatusCode);
    }

    [Fact]
    public async Task Wiki_OversizedOrLockedFile_IsSkippedAndOtherPagesStillWork()
    {
        await using var fixture = new WikiApiFixture();
        using var client = fixture.CreateClient();
        (await client.PostAsJsonAsync("/api/wiki/pages", new { path = "good", title = "Good", content = "deployment notes" })).EnsureSuccessStatusCode();
        await File.WriteAllTextAsync(Path.Combine(fixture.WikiRoot, "big.md"), new string('a', 1_100_000));
        var lockedPath = Path.Combine(fixture.WikiRoot, "locked.md");
        await File.WriteAllTextAsync(lockedPath, "locked");
        await using var held = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var list = await client.GetAsync("/api/wiki");
        var page = await client.GetAsync("/api/wiki/page?path=good");
        var search = await client.GetStringAsync("/api/wiki/search?q=deployment");

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var paths = (await list.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("path").GetString()).ToList();
        Assert.Contains("good.md", paths);
        Assert.DoesNotContain("big.md", paths);
        Assert.DoesNotContain("locked.md", paths);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("good", search);
    }

    [Fact]
    public async Task WikiSuccessfulMutations_WritePathOnlyAuditEntries()
    {
        await using var fixture = new WikiApiFixture();
        using var client = fixture.CreateClient();

        var create = await client.PostAsJsonAsync("/api/wiki/pages", new
        {
            path = "audited/create",
            title = "Audited",
            content = "SECRET-WIKI-CONTENT"
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var update = await client.PutAsJsonAsync("/api/wiki/page?path=audited%2Fcreate", new
        {
            title = "Audited Updated",
            content = "ANOTHER-SECRET-WIKI-CONTENT"
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        var rename = await client.PostAsJsonAsync("/api/wiki/rename", new
        {
            oldPath = "audited/create",
            newPath = "audited/renamed"
        });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);

        var delete = await client.DeleteAsync("/api/wiki/page?path=audited%2Frenamed&confirm=true");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(entry => entry.Action.StartsWith("wiki."))
            .OrderBy(entry => entry.CreatedAt)
            .ToListAsync();

        Assert.Collection(entries,
            entry =>
            {
                Assert.Equal("wiki.created", entry.Action);
                Assert.Equal("audited/create.md", entry.Target);
                Assert.Equal("created", entry.Outcome);
            },
            entry =>
            {
                Assert.Equal("wiki.updated", entry.Action);
                Assert.Equal("audited/create.md", entry.Target);
                Assert.Equal("updated", entry.Outcome);
            },
            entry =>
            {
                Assert.Equal("wiki.renamed", entry.Action);
                Assert.Equal("audited/renamed.md", entry.Target);
                Assert.Equal("renamed", entry.Outcome);
            },
            entry =>
            {
                Assert.Equal("wiki.deleted", entry.Action);
                Assert.Equal("audited/renamed.md", entry.Target);
                Assert.Equal("deleted", entry.Outcome);
            });

        Assert.All(entries, entry =>
        {
            Assert.Equal(string.Empty, entry.Detail);
            Assert.DoesNotContain("SECRET-WIKI-CONTENT", entry.Target + entry.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("ANOTHER-SECRET-WIKI-CONTENT", entry.Target + entry.Detail, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task WikiFailedMutations_DoNotWriteAuditEntries()
    {
        await using var fixture = new WikiApiFixture();
        using var client = fixture.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/api/wiki/pages", new { path = "../outside", title = "Outside", content = "content" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PutAsJsonAsync("/api/wiki/page?path=missing", new { title = "Missing", content = "content" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("/api/wiki/rename", new { oldPath = "missing", newPath = "moved" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.DeleteAsync("/api/wiki/page?path=missing")).StatusCode);

        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.False(await db.AuditEntries.AsNoTracking().AnyAsync(entry => entry.Action.StartsWith("wiki.")));
    }

    private sealed class WikiApiFixture : IAsyncDisposable
    {
        private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"mafbot-wiki-{Guid.NewGuid():N}.db");
        private readonly string _wikiRoot = Path.Combine(Path.GetTempPath(), $"mafbot-wiki-pages-{Guid.NewGuid():N}");
        private readonly WebApplicationFactory<Program> _factory;

        public WikiApiFixture()
        {
            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_databasePath}");
                    builder.UseSetting("Wiki:RootPath", _wikiRoot);
                });
        }

        public string WikiRoot => _wikiRoot;

        public IServiceProvider Services => _factory.Services;

        public HttpClient CreateClient() => _factory.CreateAuthenticatedClient();

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(_databasePath))
            {
                File.Delete(_databasePath);
            }

            if (Directory.Exists(_wikiRoot))
            {
                Directory.Delete(_wikiRoot, recursive: true);
            }
        }
    }
}
