using System.Security.Cryptography;
using System.Text;
using Asterly.Api.Bridges;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

public class ChatBridgeTests
{
    [Fact]
    public void AllowlistRejectsUnconfiguredChats()
    {
        var config = ChatBridgeConfig.DisabledWithAllowed([1234], null);

        Assert.True(config.IsChatAllowed(1234));
        Assert.False(config.IsChatAllowed(9999));
    }

    [Fact]
    public void PairingCodeExpiresAndOneTimeUseIsNotEnoughAfterExpiry()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var pairing = ChatBridgePairing.Create("ABC12345", now, TimeSpan.FromMinutes(10));

        Assert.False(pairing.TryMatch("wrong", now));
        Assert.True(pairing.TryMatch("ABC12345", now.AddMinutes(9)));
        Assert.True(pairing.TryMatch("abc12345", now.AddMinutes(9)));
        Assert.False(pairing.TryMatch("ABC12345", now.AddMinutes(11)));
    }

    [Theory]
    [InlineData("/status", ChatBridgeCommandKind.Status)]
    [InlineData("/stop", ChatBridgeCommandKind.Stop)]
    [InlineData("/room MAFBot", ChatBridgeCommandKind.Room)]
    [InlineData("/pair ABC12345", ChatBridgeCommandKind.Pair)]
    [InlineData("hello", ChatBridgeCommandKind.Text)]
    [InlineData("/shell ls", ChatBridgeCommandKind.Unsupported)]
    public void CommandsParseOnlySafeSupportedActions(string text, ChatBridgeCommandKind expected)
    {
        Assert.Equal(expected, ChatBridgeCommands.Parse(text).Kind);
    }

    [Fact]
    public void MessageSplittingKeepsUtf16ProviderLimitAndSeparatesParagraphs()
    {
        var text = "First paragraph\n\n" + new string('x', 30);
        var parts = ChatBridgeText.Split(text, 20);

        Assert.NotEmpty(parts);
        Assert.All(parts, part => Assert.True(part.Length <= 20));
        Assert.Equal(text, string.Concat(parts));
    }

    [Fact]
    public void BridgeTokenIsRedactedFromSupportText()
    {
        const string token = "1234567890:fake-telegram-token";
        SecretRedactor.RegisterKnownSecret(token);

        Assert.DoesNotContain(token, SecretRedactor.Redact($"telegram bot {token} failed"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FakeProviderCarriesMessageToRoomAndBotReplyOut()
    {
        var roomId = Guid.NewGuid();
        var provider = new FakeChatBridgeProvider();
        var orchestrator = new RecordingChatOrchestrator(
            new BotMessageEndEvent(roomId, Guid.NewGuid(), Guid.NewGuid(), "Developer", "NEEDS-USER: approve deployment",
                null, null, DateTimeOffset.UtcNow));

        await ChatBridgeService.RunTurnAsync(orchestrator, provider, roomId, 1234, "review the release",
            CancellationToken.None);

        Assert.Equal("review the release", orchestrator.LastMessage);
        Assert.Equal("NEEDS-USER: approve deployment", Assert.Single(provider.Sent));
    }

    [Fact]
    public async Task FakeProviderReturnsFriendlyBusyReply()
    {
        var roomId = Guid.NewGuid();
        var provider = new FakeChatBridgeProvider();
        var orchestrator = new RecordingChatOrchestrator(new RoomBusyEvent(roomId, DateTimeOffset.UtcNow));

        await ChatBridgeService.RunTurnAsync(orchestrator, provider, roomId, 1234, "hello",
            CancellationToken.None);

        Assert.Equal("Room busy: a run is already in progress.", Assert.Single(provider.Sent));
    }

    private sealed class FakeChatBridgeProvider : IChatBridgeProvider
    {
        public List<string> Sent { get; } = [];

        public Task<IReadOnlyList<ChatBridgeUpdate>> GetUpdatesAsync(long offset, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ChatBridgeUpdate>>([]);

        public Task SendTextAsync(long chatId, string text, CancellationToken ct)
        {
            Sent.Add(text);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingChatOrchestrator(OrchestratorEvent eventItem) : IGroupChatOrchestrator
    {
        public string? LastMessage { get; private set; }

        public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId,
            string userMessage,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
            bool replaceActiveRun = false,
            string senderName = "User")
        {
            LastMessage = userMessage;
            yield return eventItem;
            await Task.CompletedTask;
        }

        public Task<bool> ResolveApprovalAsync(
            Guid approvalId,
            bool approved,
            string? comment,
            CancellationToken ct = default,
            string? clientIp = null) =>
            Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }
}
