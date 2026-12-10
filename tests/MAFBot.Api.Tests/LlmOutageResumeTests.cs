using System.Runtime.CompilerServices;
using MAFBot.Api.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MAFBot.Api.Tests;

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

    private sealed class RecordingOrchestrator : IGroupChatOrchestrator
    {
        public List<(Guid RoomId, string Message)> Runs { get; } = [];
        public bool Drained { get; private set; }

        public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId, string userMessage, [EnumeratorCancellation] CancellationToken ct = default, bool replaceActiveRun = false)
        {
            Runs.Add((roomId, userMessage));
            await Task.Yield();
            yield return new RunFinishedEvent(roomId, "done", 1, DateTimeOffset.UtcNow);
            Drained = true;
        }

        public Task<bool> ResolveApprovalAsync(Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null) =>
            Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }
}
