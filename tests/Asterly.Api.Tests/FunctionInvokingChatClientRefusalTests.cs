using System.Runtime.CompilerServices;
using Asterly.Api.Agents.Providers;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Tests;

public sealed class FunctionInvokingChatClientRefusalTests
{
    [Fact]
    public async Task RefusedTerminalCommand_PassesGuidanceToTheModel()
    {
        var workspace = Directory.CreateTempSubdirectory("mafbot-refused-tool-");
        try
        {
            var provider = new LocalTerminalPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "terminal",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "powershell" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    allowedWorkspaces = workspace.FullName,
                    timeoutSeconds = "30"
                })
            };
            var bot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Dev",
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            };
            var tool = Assert.IsAssignableFrom<AIFunction>(provider.CreateTools(entry, bot.ApprovalPolicy).First());

            var modelToolResult = await InvokeToolAsync(
                tool,
                new Dictionary<string, object?>
                {
                    ["command"] = "git commit -m x",
                    ["workingDirectory"] = workspace.FullName
                });

            Assert.Contains(
                "Use 'terminal_exec_critical' (requires human approval)",
                ProviderHttpHelpers.SerializeToolResult(modelToolResult.Result),
                StringComparison.Ordinal);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OtherFunctionExceptionsRemainGenericForTheModel()
    {
        var tool = AIFunctionFactory.Create(
            (Func<string>)(() => throw new InvalidOperationException("connection failed: password=hunter2")),
            "explode");

        var modelToolResult = await InvokeToolAsync(tool, new Dictionary<string, object?>());
        var visibleResult = modelToolResult.Result?.ToString() ?? string.Empty;

        Assert.Equal("Error: Function failed.", visibleResult);
        Assert.DoesNotContain("password", visibleResult, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hunter2", visibleResult, StringComparison.Ordinal);
    }

    private static async Task<FunctionResultContent> InvokeToolAsync(AIFunction tool, IDictionary<string, object?> arguments)
    {
        var inner = new ModelCapturingChatClient(tool.Name, arguments);
        using var client = new FunctionInvokingChatClient(inner, NullLoggerFactory.Instance, null);
        await foreach (var _ in client.GetStreamingResponseAsync([], new ChatOptions { Tools = [tool] }))
        {
        }

        return Assert.Single(
            inner.Requests.Skip(1)
                .SelectMany(messages => messages)
                .SelectMany(message => message.Contents)
                .OfType<FunctionResultContent>());
    }

    private sealed class ModelCapturingChatClient(string toolName, IDictionary<string, object?> arguments) : IChatClient
    {
        private int _calls;

        public List<List<AiChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<AiChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<AiChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(messages.ToList());
            await Task.Yield();

            if (Interlocked.Increment(ref _calls) == 1)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", toolName, arguments)]);
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
