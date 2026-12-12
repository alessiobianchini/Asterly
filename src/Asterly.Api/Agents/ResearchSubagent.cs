using System.ComponentModel;
using Asterly.Api.Orchestration;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Agents;

/// <summary>
/// A read-only helper a bot can hand a lookup to. It runs in its own context and returns only a short answer, so a big
/// search or a long file never fills the caller's context window. It never gets a tool that writes, runs commands or
/// calls the network, has no helper of its own, and at most <see cref="MaxConcurrent"/> run at once (the LLM endpoint is
/// shared).
/// </summary>
public static class ResearchSubagent
{
    public const string ToolName = "research_subtask";
    public const int MaxConcurrent = 2;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    private static readonly HashSet<string> ReadOnlyToolNames = new(StringComparer.Ordinal)
    {
        "room_list_directory",
        "room_read_file",
        "room_search_files",
        "room_search_code",
        RoomMemoryIndex.SearchToolName
    };

    private static readonly SemaphoreSlim Gate = new(MaxConcurrent);

    public static bool IsReadOnlyTool(string name) => ReadOnlyToolNames.Contains(name);

    public static AIFunction Create(
        IChatClient chatClient,
        IReadOnlyList<AITool> tools,
        TimeSpan? timeout = null,
        int maxAnswerChars = 4000,
        RunTokenMeter? tokenMeter = null,
        string? endpointName = null)
    {
        var readOnly = tools.Where(t => IsReadOnlyTool(t.Name)).ToList();
        var limit = timeout ?? DefaultTimeout;

        return AIFunctionFactory.Create(
            async ([Description("A self-contained question to look up in the room's files. Say what you need back, e.g. 'which file defines X and what does it do, in 5 lines'.")] string question,
                   CancellationToken cancellationToken) =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(limit);
                var gateHeld = false;
                try
                {
                    await Gate.WaitAsync(cts.Token);
                    gateHeld = true;
                    var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
                    {
                        Name = "ResearchHelper",
                        ChatOptions = new ChatOptions
                        {
                            Instructions = "You are a read-only research helper. Look up what you are asked using only the tools you have, " +
                                           "then answer in at most 15 lines with file paths and line numbers. Do not guess: say what you did not find.",
                            Tools = readOnly
                        }
                    });
                    var response = await agent.RunAsync(question, cancellationToken: cts.Token);
                    var text = response.Text ?? string.Empty;
                    if (tokenMeter is not null)
                    {
                        // The helper runs on the caller's endpoint, so its tokens belong to the run budget. When the
                        // provider reports none, the estimate covers the question and the answer only: the helper's
                        // own intermediate tool rounds are invisible here, so the run total is a lower bound.
                        tokenMeter.Add(
                            RunTokenMeter.ProviderTokens(response.Usage),
                            question.Length + text.Length,
                            endpointName);
                    }
                    return text.Length <= maxAnswerChars
                        ? text
                        : text[..maxAnswerChars] + $"\n[answer truncated at {maxAnswerChars} characters]";
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return $"The research helper timed out after {(int)limit.TotalSeconds} s. Ask a narrower question or look it up yourself.";
                }
                finally
                {
                    if (gateHeld)
                    {
                        Gate.Release();
                    }
                }
            },
            name: ToolName,
            description: "Hand a read-only lookup (search or read files, summarize) to a helper with its own context. " +
                         "It returns a short answer, so use it instead of reading large files or long search results yourself.");
    }
}
