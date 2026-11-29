namespace MAFBot.Api.Data;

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
    public int MaxConsecutiveTurns { get; set; } = 6;
    public string PluginBindingsJson { get; set; } = "[]";
    public bool IsDirect { get; set; }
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
/// Join entity assigning a <see cref="BotDefinition"/> to a <see cref="ChatRoom"/>.
/// </summary>
public class RoomBot
{
    public Guid ChatRoomId { get; set; }
    public ChatRoom ChatRoom { get; set; } = null!;

    public Guid BotDefinitionId { get; set; }
    public BotDefinition BotDefinition { get; set; } = null!;

    public int DisplayOrder { get; set; }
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
