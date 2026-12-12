using System.Text.Json;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public class ApprovalDetailsTests
{
    private const string Marker = "...[truncated at 4000 characters]";

    [Fact]
    public void LongSerializedArguments_AreTruncatedWithAnExplicitMarker()
    {
        var call = new FunctionCallContent("c1", "github_create_issue", new Dictionary<string, object?> { ["body"] = new string('x', 5000) });

        var (_, rationale, _) = GroupChatOrchestrator.ExtractApprovalDetails(new ToolApprovalRequestContent("r1", call), "Bot");

        Assert.EndsWith(Marker, rationale);
        Assert.Equal(4000 + Marker.Length, rationale.Length);
    }

    [Fact]
    public void LongBotSuppliedRationale_IsTruncatedToo()
    {
        var call = new FunctionCallContent("c1", "shell", new Dictionary<string, object?> { ["rationale"] = new string('y', 4001) });

        var (_, rationale, _) = GroupChatOrchestrator.ExtractApprovalDetails(new ToolApprovalRequestContent("r1", call), "Bot");

        Assert.EndsWith(Marker, rationale);
    }

    [Fact]
    public void ShortArguments_AreNotMarked()
    {
        var call = new FunctionCallContent("c1", "shell", new Dictionary<string, object?> { ["command"] = new string('z', 3900) });

        var (_, rationale, _) = GroupChatOrchestrator.ExtractApprovalDetails(new ToolApprovalRequestContent("r1", call), "Bot");

        Assert.DoesNotContain("truncated", rationale);
    }

    [Fact]
    public void UnparseableArguments_AreFlaggedInTheApproval()
    {
        // What the OpenAI adapter produces when the model's tool-call JSON is cut off mid-stream.
        var call = FunctionCallContent.CreateFromParsedArguments(
            "{\"command\": \"rm -rf bu",
            "c1",
            "shell",
            json => JsonSerializer.Deserialize<Dictionary<string, object?>>(json));
        Assert.NotNull(call.Exception);

        var (title, rationale, _) = GroupChatOrchestrator.ExtractApprovalDetails(new ToolApprovalRequestContent("r1", call), "Bot");

        Assert.StartsWith("Incomplete arguments:", title);
        Assert.Contains("could not be parsed", rationale);
    }
}
