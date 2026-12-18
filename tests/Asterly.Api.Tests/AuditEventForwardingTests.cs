using System.Collections.Concurrent;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Asterly.Api.Tests;

public sealed class AuditEventForwardingTests
{
    [Fact]
    public async Task EnabledForwardingWritesSavedAuditMetadata()
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Entry();
        db.AuditEntries.Add(entry);

        await db.SaveChangesAsync();

        var forwarded = Assert.Single(fixture.Sink.Entries);
        Assert.Equal(entry.Action, forwarded.Action);
        Assert.Equal(entry.Target, forwarded.Target);
        Assert.Equal(entry.Outcome, forwarded.Outcome);
        Assert.Equal(entry.BotName, forwarded.Bot);
        Assert.Equal(entry.Actor, forwarded.Actor);
        Assert.Equal(entry.ChatRoomId, forwarded.RoomId);
        Assert.Equal(entry.RunId, forwarded.RunId);
        Assert.Equal(entry.CreatedAt, forwarded.Timestamp);
        Assert.True(await db.AuditEntries.AnyAsync(e => e.Id == entry.Id));
    }

    [Theory]
    [InlineData("turbo.mode_changed", "enabled")]
    [InlineData("turbo.mode_changed", "disabled")]
    [InlineData("endpoint.updated", "demoted_default")]
    [InlineData("room.history.cleared", "cancelled_active_run")]
    [InlineData("chat.purge", "succeeded")]
    [InlineData("approval.taint", "escalate")]
    public async Task ForwardingRetainsRecognizedSecurityOutcomes(string action, string outcome)
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Entry();
        entry.Action = action;
        entry.Outcome = outcome;
        db.AuditEntries.Add(entry);
        await db.SaveChangesAsync();

        Assert.Equal(outcome, Assert.Single(fixture.Sink.Entries).Outcome);
    }

    [Fact]
    public async Task ForwardingIsOffWhenNotConfigured()
    {
        await using var fixture = new Fixture();
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Entry();
        db.AuditEntries.Add(entry);

        await db.SaveChangesAsync();

        Assert.Empty(fixture.Sink.Entries);
        Assert.Equal(0, fixture.Sink.Calls);
        Assert.True(await db.AuditEntries.AnyAsync(e => e.Id == entry.Id));
    }

    [Fact]
    public async Task SinkExceptionDoesNotFailSaveOrLoseTheRow()
    {
        await using var fixture = new Fixture(enabled: true);
        fixture.Sink.Throw = true;
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Entry();
        db.AuditEntries.Add(entry);

        await db.SaveChangesAsync();

        Assert.Equal(1, fixture.Sink.Calls);
        Assert.True(await db.AuditEntries.AsNoTracking().AnyAsync(e => e.Id == entry.Id));
    }

    [Fact]
    public async Task SinkWarningsAreOncePerOutageAndResumeAfterRecovery()
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();

        foreach (var fails in new[] { true, true, false, true })
        {
            fixture.Sink.Throw = fails;
            db.AuditEntries.Add(Entry());
            await db.SaveChangesAsync();
        }

        Assert.Equal(4, await db.AuditEntries.CountAsync());
        Assert.Single(fixture.Sink.Entries);
        Assert.Equal(2, fixture.Logs.Entries.Count(entry =>
            entry.Category == typeof(AuditForwarder).FullName && entry.Level == LogLevel.Warning));
        Assert.DoesNotContain(fixture.Logs.Entries, entry => entry.Message.Contains("simulated failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForwardedMetadataIsRedactedAndExcludesFreeText()
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Entry();
        entry.Action = "approval.resolved";
        entry.Target = "Approve user-private-message --token=secret-in-title";
        entry.Detail = "private-message-body and unredacted-tool-arguments";
        entry.Actor = "Bearer known-token-value";
        db.AuditEntries.Add(entry);

        await db.SaveChangesAsync();

        var forwarded = JsonSerializer.Serialize(Assert.Single(fixture.Sink.Entries));
        Assert.DoesNotContain("private-message", forwarded);
        Assert.DoesNotContain("unredacted-tool-arguments", forwarded);
        Assert.DoesNotContain("known-token-value", forwarded);
        Assert.DoesNotContain("secret-in-title", forwarded);
    }

    [Fact]
    public async Task ApprovalWithoutExplicitActorIncludesTheProcessOsUser()
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = AuditLog.Create("approval.resolved", Guid.NewGuid(), "bot", "Sensitive approval title", "Approved", null,
            runId: Guid.NewGuid());
        db.AuditEntries.Add(entry);

        await db.SaveChangesAsync();

        var forwarded = Assert.Single(fixture.Sink.Entries);
        Assert.Equal($"os:{entry.OsUser}", forwarded.Actor);
        Assert.Equal(entry.RunId, forwarded.RunId);
    }

    [Fact]
    public async Task ApprovalDecisionReachesInjectedEventWriterWithStableIdAndSafeFields()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var fixture = new Fixture(enabled: true, useEventLogWriter: true);
        fixture.Writer.Exists = true;
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var room = new ChatRoom { Id = Guid.NewGuid(), Name = "test-room" };
        var runId = Guid.NewGuid();
        var approvals = new[]
        {
            new PendingApproval { Id = Guid.NewGuid(), ChatRoom = room, BotName = "bot", Title = "Sensitive approval title" },
            new PendingApproval { Id = Guid.NewGuid(), ChatRoom = room, BotName = "bot", Title = "Another title" },
        };
        db.PendingApprovals.AddRange(approvals);
        await db.SaveChangesAsync();
        var registry = scope.ServiceProvider.GetRequiredService<InMemoryRunRegistry>();
        Assert.NotNull(registry.TryRegisterRun(room.Id, replace: false, runId));
        var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
        foreach (var approval in approvals)
        {
            registry.RegisterApproval(approval.Id);
            Assert.True(await orchestrator.ResolveApprovalAsync(approval.Id, true, "secret detail"));
        }

        Assert.Equal(1, fixture.Writer.SourceChecks);
        Assert.Equal(2, fixture.Writer.Writes.Count);
        Assert.Equal(fixture.Writer.Writes[0].EventId, fixture.Writer.Writes[1].EventId);
        var first = fixture.Writer.Writes[0];
        Assert.Equal("Asterly", first.Source);
        using var json = JsonDocument.Parse(first.Message);
        Assert.Equal("approval.resolved", json.RootElement.GetProperty("Action").GetString());
        Assert.Equal(runId, json.RootElement.GetProperty("RunId").GetGuid());
        Assert.Equal($"os:{Environment.UserName}", json.RootElement.GetProperty("Actor").GetString());
        Assert.DoesNotContain("Sensitive approval title", first.Message);
        Assert.DoesNotContain("secret detail", first.Message);
    }

    [Fact]
    public async Task TransactionForwardsOnlyAfterCommitNotRollback()
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            db.AuditEntries.Add(Entry());
            await db.SaveChangesAsync();
            Assert.Empty(fixture.Sink.Entries);
            await transaction.RollbackAsync();
        }

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            db.AuditEntries.Add(Entry());
            await db.SaveChangesAsync();
            Assert.Empty(fixture.Sink.Entries);
            await transaction.CommitAsync();
        }

        Assert.Single(fixture.Sink.Entries);
    }

    [Fact]
    public async Task RollbackToSavepointDoesNotForwardRolledBackAudit()
    {
        await using var fixture = new Fixture(enabled: true);
        using var client = fixture.Factory.CreateAuthenticatedClient();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var first = Entry();
        db.AuditEntries.Add(first);
        await db.SaveChangesAsync();
        await transaction.CreateSavepointAsync("audit_checkpoint");
        var second = Entry();
        second.Target = "rolled_back";
        db.AuditEntries.Add(second);
        await db.SaveChangesAsync();
        await transaction.RollbackToSavepointAsync("audit_checkpoint");
        await transaction.CommitAsync();

        Assert.Equal(first.Target, Assert.Single(fixture.Sink.Entries).Target);
        Assert.False(await db.AuditEntries.AsNoTracking().AnyAsync(entry => entry.Id == second.Id));
    }

    [Fact]
    public void MissingEventSourceDisablesSinkAndWarnsOnlyOnce()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var logs = new ScopeCapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var writer = new FakeEventLogWriter { Exists = false };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:EventLog:Source"] = "EventLog",
        }).Build();
        var sink = new EventLogAuditSink(configuration, loggerFactory.CreateLogger<EventLogAuditSink>(), writer);
        var forwarded = AuditLog.Forwardable(Entry());

        sink.Write(forwarded);
        sink.Write(forwarded);

        Assert.Equal(1, writer.SourceChecks);
        Assert.Empty(writer.Writes);
        Assert.Single(logs.Entries, entry => entry.Level == LogLevel.Warning);
    }

    private static AuditEntry Entry() => new()
    {
        Id = Guid.NewGuid(),
        CreatedAt = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
        Action = "tool.call",
        Target = "file_read",
        Outcome = "done",
        BotName = "tester",
        Actor = "operator",
        ChatRoomId = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        Detail = "private tool arguments",
    };

    private sealed class FakeSink : IAuditSink
    {
        public readonly ConcurrentQueue<AuditForwardedEntry> Entries = new();
        public int Calls;
        public bool Throw;

        public void Write(AuditForwardedEntry entry)
        {
            Interlocked.Increment(ref Calls);
            if (Throw)
            {
                throw new InvalidOperationException("simulated failure");
            }
            Entries.Enqueue(entry);
        }
    }

    private sealed class FakeEventLogWriter : IEventLogWriter
    {
        public bool Exists;
        public int SourceChecks;
        public readonly List<(string Source, string Message, int EventId)> Writes = [];

        public bool IsApplicationSource(string source)
        {
            SourceChecks++;
            return Exists;
        }

        public void Write(string source, string message, int eventId) => Writes.Add((source, message, eventId));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("asterly-audit-forward-").FullName;
        private readonly string _connectionString;

        public Fixture(bool enabled = false, bool useEventLogWriter = false)
        {
            _connectionString = $"Data Source={Path.Combine(_directory, "mafbot.db")}";
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            {
                host.UseSetting("ConnectionStrings:DefaultConnection", _connectionString);
                if (enabled)
                {
                    host.UseSetting("Audit:EventLog:Enabled", "true");
                }
                host.ConfigureLogging(logging => logging.AddProvider(Logs));
                host.ConfigureServices(services =>
                {
                    if (useEventLogWriter)
                    {
                        services.AddSingleton<IEventLogWriter>(Writer);
                    }
                    else
                    {
                        services.AddSingleton<IAuditSink>(Sink);
                    }
                });
            });
        }

        public FakeSink Sink { get; } = new();
        public FakeEventLogWriter Writer { get; } = new();
        public ScopeCapturingLoggerProvider Logs { get; } = new();
        public WebApplicationFactory<Program> Factory { get; }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            using var connection = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(connection);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
