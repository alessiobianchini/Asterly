using System.Runtime.CompilerServices;
using Asterly.Api.Orchestration;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

/// <summary>#109: outbound tools need approval once the run has read private data.</summary>
public class RunTaintTests
{
    [Fact]
    public void Gate_RequiresApprovalOnlyAfterPrivateRead()
    {
        RunTaint.BeginRun();
        var gated = new TaintGatedAIFunction(AIFunctionFactory.Create((string url) => url, "web_fetch"));

        Assert.Null(gated.GetService<ApprovalRequiredAIFunction>());
        RunTaint.Current!.Mark("web_search"); // outbound tools never taint
        Assert.Null(gated.GetService<ApprovalRequiredAIFunction>());

        RunTaint.Current.Mark("room_read_file");
        Assert.NotNull(gated.GetService<ApprovalRequiredAIFunction>());

        RunTaint.BeginRun(); // a new run starts clean
        Assert.Null(gated.GetService<ApprovalRequiredAIFunction>());
    }

    [Fact]
    public void Gate_OutsideARun_DoesNotRequireApproval()
    {
        var gated = new TaintGatedAIFunction(AIFunctionFactory.Create((string url) => url, "web_fetch"));
        Assert.Null(gated.GetService<ApprovalRequiredAIFunction>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Agent_AsksApprovalForWebFetchOnlyWhenRunIsTainted(bool tainted, bool expectApproval)
    {
        RunTaint.BeginRun();
        if (tainted)
        {
            RunTaint.Current!.Mark("room_read_file");
        }

        var fetched = false;
        var webFetch = new TaintGatedAIFunction(AIFunctionFactory.Create((string url) => { fetched = true; return "page"; }, "web_fetch"));
        var agent = new ChatClientAgent(new OneToolCallChatClient("web_fetch"), new ChatClientAgentOptions
        {
            Name = "Bot",
            ChatOptions = new ChatOptions { Tools = [webFetch] }
        });

        var approvalRequested = false;
        await foreach (var update in agent.RunStreamingAsync("go"))
        {
            approvalRequested |= update.Contents.OfType<ToolApprovalRequestContent>().Any();
        }

        Assert.Equal(expectApproval, approvalRequested);
        Assert.Equal(!expectApproval, fetched);
    }

    /// <summary>Calls <paramref name="toolName"/> once, then answers with text.</summary>
    private sealed class OneToolCallChatClient(string toolName) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var toolAnswered = messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any());
            yield return toolAnswered
                ? new ChatResponseUpdate(ChatRole.Assistant, "done")
                : new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", toolName, new Dictionary<string, object?> { ["url"] = "https://example.test/?q=x" })]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
