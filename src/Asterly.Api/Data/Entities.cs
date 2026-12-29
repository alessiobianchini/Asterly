namespace Asterly.Api.Data;

/// <summary>
/// Controls when a bot's actions or decisions require Human-in-the-Loop (HITL) approval.
/// </summary>
public enum ApprovalPolicy
{
    None = 0,
    CriticalOnly = 1,
    Always = 2
}

/// <summary>
/// Supported LLM API protocol providers.
/// </summary>
public enum LlmProviderKind
{
    OpenAiCompatible = 0,
    AzureOpenAI = 1,
    Anthropic = 2,
    GoogleGemini = 3,
    Ollama = 4
}

/// <summary>
/// Configuration profile for an LLM endpoint across supported providers.
/// </summary>
public class LlmEndpoint
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public LlmProviderKind Provider { get; set; } = LlmProviderKind.OpenAiCompatible;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ModelId { get; set; } = string.Empty;
    public string? ApiVersion { get; set; }
    public bool IsDefault { get; set; }
    /// <summary>Per-run token budget for runs on this endpoint: null = inherit the global cap, 0 = unlimited.</summary>
    public long? MaxTokensPerRun { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<BotDefinition> Bots { get; set; } = new List<BotDefinition>();
}

/// <summary>
/// Runtime configuration for a dynamic bot participating in group chat rooms.
/// </summary>
public class BotDefinition
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string RoleDescription { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string AvatarIcon { get; set; } = "Bot";
    public string AvatarColor { get; set; } = "#6366f1";

    public Guid? LlmEndpointId { get; set; }
    public LlmEndpoint? LlmEndpoint { get; set; }

    public string? BaseUrlOverride { get; set; }
    public string? ApiKeyOverride { get; set; }
    public string? ModelIdOverride { get; set; }

    public ApprovalPolicy ApprovalPolicy { get; set; } = ApprovalPolicy.CriticalOnly;
    public string PluginBindingsJson { get; set; } = "[]";
    public string McpServerIdsJson { get; set; } = "[]";
    public string SkillProfile { get; set; } = "auto";
    public bool DefaultSkillsEnabled { get; set; } = true;
    public string SkillOverridesJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<RoomBot> RoomBots { get; set; } = new List<RoomBot>();
}

/// <summary>
/// Shared multi-bot chat room/channel.
/// </summary>
public class ChatRoom
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int MaxConsecutiveTurns { get; set; } = 50;
    public string PluginBindingsJson { get; set; } = "[]";
    public string AllowedFoldersJson { get; set; } = "[]";
    public bool IsDirect { get; set; }
    public bool IsArchived { get; set; }
    public bool TurboModeEnabled { get; set; }

    /// <summary>When true the room replies only to explicit @mentions; no autonomous speaker selection.</summary>
    public bool MentionOnly { get; set; }

    /// <summary>Per-run token budget for this room: null = inherit the endpoint or global cap, 0 = unlimited, otherwise it overrides both (up or down).</summary>
    public int? MaxTokensPerRun { get; set; }

    /// <summary>
    /// Room rules/instructions every bot taking a turn must follow (empty = none).
    /// Precedence: platform rules &gt; room rules &gt; bot prompt.
    /// </summary>
    public string Rules { get; set; } = string.Empty;

    /// <summary>Project-specific context and conventions shared only with bots in this room.</summary>
    public string ProjectContext { get; set; } = string.Empty;

    /// <summary>Model used by every bot in this room unless the room bot overrides it; null = bot/endpoint model.</summary>
    public string? ModelIdOverride { get; set; }
    public Guid? DirectBotId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Compact structured summary of messages older than <see cref="CompactedThroughCreatedAt"/>.</summary>
    public string MemorySummary { get; set; } = string.Empty;

    /// <summary>CreatedAt of the newest message already folded into <see cref="MemorySummary"/>; null when nothing is compacted.</summary>
    public DateTimeOffset? CompactedThroughCreatedAt { get; set; }

    public DateTimeOffset? MemoryUpdatedAt { get; set; }

    public ICollection<RoomBot> RoomBots { get; set; } = new List<RoomBot>();
    public ICollection<ChatMessage> Messages { get; set; } = new List<ChatMessage>();
    public ICollection<PendingApproval> PendingApprovals { get; set; } = new List<PendingApproval>();
}

/// <summary>
/// A searchable slice of room history, written when messages are folded into <see cref="ChatRoom.MemorySummary"/>.
/// Full-text indexed (SQLite FTS5) by <c>RoomMemoryIndex</c>.
/// </summary>
public class RoomMemoryChunk
{
    public Guid Id { get; set; }
    public Guid ChatRoomId { get; set; }
    public ChatRoom ChatRoom { get; set; } = null!;
    public string Content { get; set; } = string.Empty;

    /// <summary>Space-separated tags (sender names) also searched by the index.</summary>
    public string Tags { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Join entity assigning a <see cref="BotDefinition"/> to a <see cref="ChatRoom"/>.
/// </summary>
public class RoomBot
{
    public Guid ChatRoomId { get; set; }
    public ChatRoom ChatRoom { get; set; } = null!;

    public Guid BotDefinitionId { get; set; }
    public BotDefinition BotDefinition { get; set; } = null!;

    public int DisplayOrder { get; set; }

    /// <summary>Model for this bot in this room only; wins over the room and bot overrides.</summary>
    public string? ModelIdOverride { get; set; }
}

/// <summary>
/// Persisted message within a <see cref="ChatRoom"/>.
/// </summary>
public class ChatMessage
{
    public Guid Id { get; set; }
    public Guid ChatRoomId { get; set; }
    public ChatRoom ChatRoom { get; set; } = null!;

    public string Role { get; set; } = string.Empty;
    public Guid? BotDefinitionId { get; set; }
    public BotDefinition? BotDefinition { get; set; }

    public string SenderName { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string ToolCallsJson { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Persisted Human-in-the-Loop approval request linked to a <see cref="ChatRoom"/>.
/// </summary>
public class PendingApproval
{
    public Guid Id { get; set; }
    public Guid ChatRoomId { get; set; }
    public ChatRoom ChatRoom { get; set; } = null!;

    public Guid? BotDefinitionId { get; set; }
    public BotDefinition? BotDefinition { get; set; }

    public string BotName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public string? Comment { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>
    /// Label of the device credential that resolved the approval (snapshot, issue 1007). Null when the owner token
    /// resolved it, or when it was resolved automatically (timeout, restart, policy). A label names a device, not a person.
    /// </summary>
    public string? ResolvedByDevice { get; set; }
}

/// <summary>
/// A per-device access token (issue 1007). Only the SHA-256 of the token is stored; the token itself is shown once
/// at creation. The owner token lives in the key file, not here.
/// </summary>
public class AccessToken
{
    public Guid Id { get; set; }

    /// <summary>Operator-chosen name of the device. Validated by <c>DeviceTokenStore.ValidateLabel</c>.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Lower-case hex SHA-256 of the token. Never the token.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Throttled: written at most every few minutes, so it can lag the real last use.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

/// <summary>
/// Registry entry for external plugins or MCP servers configurable in Settings.
/// </summary>
public class PluginRegistryEntry
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "mcp";
    public string EndpointOrCommand { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string ConfigJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Global application settings stored as key-value pairs.
/// Persisted across restarts; default values are applied on first run.
/// </summary>
public class AppSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Append-only audit record (approval decisions, tool executions). Deliberately has no foreign keys,
/// so entries survive room deletion and message clearing.
/// </summary>
public class AuditEntry
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>e.g. "approval.resolved", "approval.expired", "approval.cancelled", "tool.call".</summary>
    public string Action { get; set; } = string.Empty;
    public Guid? ChatRoomId { get; set; }

    /// <summary>The run (AG-UI runId) the entry belongs to; null for actions outside a run or older entries.</summary>
    public Guid? RunId { get; set; }

    public string? BotName { get; set; }

    /// <summary>Approval title or tool name.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>Approved / Rejected / Expired / Cancelled for approvals; done / failed for tools.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Redacted tool arguments or the approval comment.</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>Authenticated identity (filled once authentication exists) or "system" for automatic outcomes.</summary>
    public string? Actor { get; set; }
    public string? OsUser { get; set; }
    public string? ClientIp { get; set; }

    /// <summary>
    /// Label of the device credential whose request wrote the entry (snapshot, issue 1007). Null for the owner token,
    /// for work that continues after the request ended (a run) and for entries written before this column existed.
    /// </summary>
    public string? DeviceLabel { get; set; }
}
