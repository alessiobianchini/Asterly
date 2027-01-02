using Asterly.Api.Orchestration;

namespace Asterly.Desktop;

/// <summary>What the tray balloon says for a run event, or null when the event has no balloon.</summary>
internal static class RunNotificationText
{
    internal static (string Title, string Text, bool NeedsAction)? For(OrchestratorEvent item, string roomName) => item switch
    {
        ApprovalRequiredEvent approval => ($"Approval needed: {roomName}", $"{approval.BotName}: {approval.Title}", true),
        // The feed publishes a bot reply only when it asks for the user, and that reply also pauses the room's automation.
        BotMessageEndEvent reply => ($"Your input is needed: {roomName}", $"{reply.BotName}: {RoomAutomation.NeedsUserRequest(reply.Content)}", true),
        RunErrorEvent failed => ($"Run stopped: {roomName}", failed.Message, true),
        RunFinishedEvent finished => ($"Run finished: {roomName}", finished.Reason, false),
        _ => null
    };
}
