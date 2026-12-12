using System.Runtime.CompilerServices;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public class LlmOutageResumeTests
{
    [Fact]
    public async Task ResumeRoom_RunsTheRoomWithTheResumeMessageAndDrainsTheRun()
    {
        var orchestrator = new RecordingOrchestrator();
        var services = new ServiceCollection().AddScoped<IGroupChatOrchestrator>(_ => orchestrator).BuildServiceProvider();
        var service = new LlmOutageRecoveryService(
            services.GetRequiredService<IServiceScopeFactory>(),
            new LlmOutageRegistry(),
            new ConfigurationBuilder().Build(),
            NullLogger<LlmOutageRecoveryService>.Instance);
        var room = Guid.NewGuid();

        await service.ResumeRoomAsync(room, CancellationToken.None);

        Assert.Equal((room, LlmOutageRecovery.ResumeMessage), Assert.Single(orchestrator.Runs));
        Assert.True(orchestrator.Drained);
    }

    [Fact]
    public async Task ResumeRoom_AddressesTheBotThatWasSpeaking_SoMentionOnlyRoomsContinue()
    {
        var orchestrator = new RecordingOrchestrator();
        var services = new ServiceCollection().AddScoped<IGroupChatOrchestrator>(_ => orchestrator).BuildServiceProvider();
        var registry = new LlmOutageRegistry();
        var service = new LlmOutageRecoveryService(
            services.GetRequiredService<IServiceScopeFactory>(),
            registry,
            new ConfigurationBuilder().Build(),
            NullLogger<LlmOutageRecoveryService>.Instance);
        var room = Guid.NewGuid();
        registry.RecordFailure(room, "Developer");

        await service.ResumeRoomAsync(room, CancellationToken.None);

        Assert.Equal((room, "@Developer " + LlmOutageRecovery.ResumeMessage), Assert.Single(orchestrator.Runs));
    }

    [Fact]
    public async Task ResumeRoom_SendsThePromptAsTheSystemNotAsTheUser()
    {
        var orchestrator = new RecordingOrchestrator();
        var service = ServiceFor(orchestrator, new LlmOutageRegistry());

        await service.ResumeRoomAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(LlmOutageRecovery.ResumeSender, Assert.Single(orchestrator.Senders));
        Assert.NotEqual("User", LlmOutageRecovery.ResumeSender);
    }

    [Fact]
    public async Task ResumeRoom_ThatProducedNoTurn_DoesNotCountTowardMaxResumes()
    {
        var registry = new LlmOutageRegistry();
        var room = Guid.NewGuid();
        registry.RecordFailure(room, "Developer");
        registry.MarkResumed(room);
        var service = ServiceFor(new RecordingOrchestrator { TurnsToReport = 0 }, registry);

        await service.ResumeRoomAsync(room, CancellationToken.None);

        Assert.Equal(0, Assert.Single(registry.Snapshot()).Resumes);
    }

    [Fact]
    public async Task ResumeRoom_ThatFailedAgain_StaysCounted_SoTheLoopIsBounded()
    {
        var registry = new LlmOutageRegistry();
        var room = Guid.NewGuid();
        registry.RecordFailure(room, "Developer");
        registry.MarkResumed(room);
        var service = ServiceFor(new RecordingOrchestrator { FailWithRunError = true }, registry);

        await service.ResumeRoomAsync(room, CancellationToken.None);

        Assert.Equal(1, Assert.Single(registry.Snapshot()).Resumes);
    }

    [Fact]
    public async Task ResumeRoom_ThatKeepsProducingNoTurn_IsRefundedOnlyOnce()
    {
        var registry = new LlmOutageRegistry();
        var room = Guid.NewGuid();
        registry.RecordFailure(room, "Developer");
        var service = ServiceFor(new RecordingOrchestrator { TurnsToReport = 0 }, registry);

        for (var i = 0; i < 5; i++)
        {
            registry.MarkResumed(room);
            await service.ResumeRoomAsync(room, CancellationToken.None);
        }

        // One refund, then every further empty resume counts: the room reaches MaxResumes and is given up.
        Assert.Equal(4, Assert.Single(registry.Snapshot()).Resumes);
    }

    [Fact]
    public async Task ResumeRoom_ThatProducedATurn_KeepsTheResumeCounted()
    {
        var registry = new LlmOutageRegistry();
        var room = Guid.NewGuid();
        registry.RecordFailure(room, "Developer");
        registry.MarkResumed(room);
        var service = ServiceFor(new RecordingOrchestrator(), registry);

        await service.ResumeRoomAsync(room, CancellationToken.None);

        Assert.Equal(1, Assert.Single(registry.Snapshot()).Resumes);
    }

    private static LlmOutageRecoveryService ServiceFor(IGroupChatOrchestrator orchestrator, LlmOutageRegistry registry)
    {
        var services = new ServiceCollection().AddScoped(_ => orchestrator).BuildServiceProvider();
        return new LlmOutageRecoveryService(
            services.GetRequiredService<IServiceScopeFactory>(),
            registry,
            new ConfigurationBuilder().Build(),
            NullLogger<LlmOutageRecoveryService>.Instance);
    }

    private sealed class RecordingOrchestrator : IGroupChatOrchestrator
    {
        public List<(Guid RoomId, string Message)> Runs { get; } = [];
        public bool Drained { get; private set; }

        public int TurnsToReport { get; init; } = 1;
        public bool FailWithRunError { get; init; }
        public List<string> Senders { get; } = [];

        public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId, string userMessage, [EnumeratorCancellation] CancellationToken ct = default, bool replaceActiveRun = false,
            string senderName = "User")
        {
            Runs.Add((roomId, userMessage));
            Senders.Add(senderName);
            await Task.Yield();
            if (FailWithRunError)
            {
                yield return new RunErrorEvent(roomId, "LLM endpoint 'x' is unreachable", DateTimeOffset.UtcNow);
                Drained = true;
                yield break;
            }

            yield return new RunFinishedEvent(roomId, "done", TurnsToReport, DateTimeOffset.UtcNow);
            Drained = true;
        }

        public Task<bool> ResolveApprovalAsync(Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null) =>
            Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }
}
