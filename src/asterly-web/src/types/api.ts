export type ApprovalPolicy = 'None' | 'CriticalOnly' | 'Always'

export interface BotSkillPreferences {
  skillProfile: string
  defaultSkillsEnabled: boolean
  skillOverridesJson: string
}

export interface BotSkillCatalog {
  skills: {
    id: string
    name: string
    purpose: string
    instructions: string
    sourceUrl: string
    license: string
    licenseUrl: string
  }[]
  profiles: { id: string; name: string; botNames: string[]; skillIds: string[] }[]
  licenseNotice: string
}

export interface BotResponse {
  id: string
  name: string
  roleDescription: string
  systemPrompt: string
  isEnabled: boolean
  avatarIcon: string
  avatarColor: string
  llmEndpointId: string | null
  baseUrlOverride: string | null
  hasApiKeyOverride: boolean
  modelIdOverride: string | null
  approvalPolicy: ApprovalPolicy
  pluginBindingsJson: string
  mcpServerIdsJson: string
  createdAt: string
  /** The stored API key override cannot be decrypted on this machine and is treated as missing. */
  secretUnreadable?: boolean
  skillProfile?: string
  defaultSkillsEnabled?: boolean
  skillOverridesJson?: string
}

export interface BotUpsertRequest {
  name: string
  roleDescription?: string | null
  systemPrompt?: string | null
  isEnabled?: boolean | null
  avatarIcon?: string | null
  avatarColor?: string | null
  llmEndpointId?: string | null
  baseUrlOverride?: string | null
  apiKeyOverride?: string | null
  modelIdOverride?: string | null
  approvalPolicy?: ApprovalPolicy | null
  pluginBindingsJson?: string | null
  mcpServerIdsJson?: string | null
  skillProfile?: string | null
  defaultSkillsEnabled?: boolean | null
  skillOverridesJson?: string | null
}

export type LlmProviderKind =
  | 'OpenAiCompatible'
  | 'AzureOpenAI'
  | 'Anthropic'
  | 'GoogleGemini'
  | 'Ollama'

export interface LlmProviderDescriptor {
  id: LlmProviderKind
  displayName: string
  defaultBaseUrl: string
  requiresApiKey: boolean
  requiresApiVersion: boolean
  defaultApiVersion: string | null
  modelIdLabel: string
  defaultModelPlaceholder: string
  supportsModelDiscovery: boolean
}

export interface LlmEndpointResponse {
  id: string
  name: string
  provider: LlmProviderKind
  baseUrl: string
  hasApiKey: boolean
  modelId: string
  apiVersion: string | null
  isDefault: boolean
  createdAt: string
  /** The stored API key cannot be decrypted on this machine and is treated as missing. */
  secretUnreadable?: boolean
  /** Per-run token budget for this endpoint: null = inherit the global cap, 0 = unlimited. */
  maxTokensPerRun?: number | null
}

export interface LlmEndpointUpsertRequest {
  name: string
  provider?: LlmProviderKind | null
  baseUrl: string
  apiKey?: string | null
  modelId?: string | null
  apiVersion?: string | null
  isDefault?: boolean | null
  /** -1 resets to inherit, 0 = unlimited; omit to keep the stored value. */
  maxTokensPerRun?: number | null
}

export interface DiscoverModelsResponse {
  models: string[]
}

export interface PluginResponse {
  id: string
  name: string
  kind: string
  endpointOrCommand: string
  isEnabled: boolean
  configJson: string
  createdAt: string
  /** At least one stored secret in configJson cannot be decrypted on this machine. */
  secretUnreadable?: boolean
  /** The webhook URL or connection-string password this plugin needs is empty (for example after a restore without secrets). */
  secretMissing?: boolean
}

export interface PluginUpsertRequest {
  name: string
  kind?: string | null
  endpointOrCommand?: string | null
  isEnabled?: boolean | null
  configJson?: string | null
}

/** One row of the tool-usage summary (issue 609): a plugin or bot name with its call and failure counts. */
export interface PluginUsageRow {
  name: string
  calls: number
  failures: number
  /** ISO timestamp of the newest matching entry, or null when the group has no usable timestamp. */
  lastUsedAt: string | null
}

/** GET /api/audit/plugin-usage. Rows without a plugin are grouped under the name "unknown". */
export interface PluginUsageResponse {
  byPlugin: PluginUsageRow[]
  byBot: PluginUsageRow[]
}

export interface RoomBotSummary {
  id: string
  name: string
  roleDescription: string
  avatarIcon: string
  avatarColor: string
  isEnabled: boolean
  displayOrder: number
  /** Model for this bot in this room only; wins over the room and bot overrides. */
  modelIdOverride?: string | null
}

export interface RoomResponse {
  id: string
  name: string
  maxConsecutiveTurns: number
  pluginBindingsJson?: string
  isDirect?: boolean
  directBotId?: string | null
  createdAt: string
  bots: RoomBotSummary[]
  mentionOnly?: boolean
  maxTokensPerRun?: number | null
  /** Rules every bot in the room must follow (empty = none). */
  rules?: string
  /** Project context and conventions shared only with bots in this room. */
  projectContext?: string
  turboModeEnabled: boolean
  isArchived?: boolean
  allowedFoldersJson?: string
  /** Model for every bot in this room unless a room bot overrides it. */
  modelIdOverride?: string | null
}

export interface RoomUpsertRequest {
  name: string
  maxConsecutiveTurns?: number
  mentionOnly?: boolean
  /** -1 resets the room to inherit the endpoint or global budget, 0 = unlimited. */
  maxTokensPerRun?: number
  /** Omit to keep the current rules; an empty string clears them. */
  rules?: string
  /** Omit to keep the current project context; an empty string clears it. */
  projectContext?: string
  botIds?: string[]
  pluginBindingsJson?: string
  allowedFoldersJson?: string
  /** Omit to keep the current override; an empty string clears it. */
  modelIdOverride?: string
  /** Per-bot model overrides keyed by bot id (create only). */
  botModelIdOverrides?: Record<string, string>
}

/** Effective per-room automation state; a null field in a request means "keep the configured value". */
export interface RoomAutomationResponse {
  heartbeatEnabled: boolean
  heartbeatMinutes: number
  watchdogEnabled: boolean
  stallMinutes: number
  /** The text the heartbeat actually posts: the room's own, else appsettings, else the app default (issue 581). */
  heartbeatPrompt?: string
  /** The text the stall watchdog posts, resolved the same way. */
  watchdogMessage?: string
}

export interface RoomAutomationRequest {
  heartbeatEnabled?: boolean | null
  heartbeatMinutes?: number | null
  watchdogEnabled?: boolean | null
  stallMinutes?: number | null
  /** Omit to keep the stored text; an empty string clears the override so the default applies again (issue 581). */
  heartbeatPrompt?: string | null
  /** Omit to keep the stored text; an empty string clears the override so the default applies again. */
  watchdogMessage?: string | null
}

/**
 * The same state plus the ETag naming it. A save carries that tag as If-Match, so the server can refuse a write
 * whose starting state no longer exists instead of letting it silently undo another tab's change (issue 577).
 */
export type RoomAutomationState = RoomAutomationResponse & { etag: string }

export interface RoomIndexStatus {
  state: 'Idle' | 'Indexing' | 'Ready' | 'Error' | number
  indexedFileCount: number
  lastIndexedAt?: string | null
  errorMessage?: string | null
}

export interface FolderEntry {
  name: string
  fullPath: string
}

export interface FolderBrowseResponse {
  currentPath: string
  parentPath?: string | null
  folders: FolderEntry[]
}

export interface AgentSkillItem {
  name: string
  description: string
  source: 'global' | 'room'
  path: string
  active: boolean
  room: string | null
  /** Rooms whose own skill of the same name wins over this global one. */
  overriddenInRooms: string[]
}

export interface AgentSkillsResponse {
  globalFolder: string
  skills: AgentSkillItem[]
  invalid: { path: string; reason: string; room: string | null }[]
}

export interface ChatMessageToolCall {
  id: string
  name: string
  status: 'running' | 'pending' | 'done' | 'failed' | 'refused'
  error?: string
  /** Redacted arguments (JSON text) and run time, sent live with TOOL_CALL_END; not stored with the message. */
  arguments?: string
  argumentsTruncated?: boolean
  durationMs?: number
}

export interface ChatMessageResponse {
  id: string
  chatRoomId: string
  role: 'user' | 'assistant' | string
  botDefinitionId: string | null
  senderName: string
  content: string
  toolCallsJson?: string
  createdAt: string
  avatarIcon?: string
  avatarColor?: string
  isStreaming?: boolean
  /** Sent while a run was active: stored, delivered to the bots at the next turn boundary. */
  queued?: boolean
  /** Queued while a run was active, but the run ended before the bots read it (issue 392). */
  undelivered?: boolean
  reasoning?: string
  toolCalls?: ChatMessageToolCall[]
  modelName?: string | null
  tokenCount?: number | null
}

export interface PendingApprovalResponse {
  id: string
  chatRoomId: string
  botDefinitionId: string | null
  botName: string
  title: string
  rationale: string
  impact: string
  status: 'Pending' | 'Approved' | 'Rejected' | string
  comment: string | null
  createdAt: string
  resolvedAt: string | null
}

export interface ResolveApprovalRequest {
  approved: boolean
  comment: string | null
}

export interface ResolveApprovalResponse {
  approvalId: string
  approved: boolean
  resolved: boolean
}

export type AguiEvent =
  | {
      type: 'RUN_STARTED'
      threadId: string
      runId: string
      timestamp: string
    }
  | {
      type: 'TEXT_MESSAGE_START'
      messageId: string
      role: string
      botId: string
      botName: string
      avatarIcon: string
      avatarColor: string
      timestamp: string
    }
  | {
      type: 'TEXT_MESSAGE_CONTENT'
      messageId: string
      delta: string
      timestamp: string
    }
  | {
      type: 'TEXT_MESSAGE_END'
      messageId: string
      botId: string
      botName: string
      /** Final saved text; absent from older servers. */
      content?: string
      /** Model name used (e.g., "openai/gpt-4o"); absent from older servers. */
      modelName?: string
      /** Token count for this message; absent from older servers. */
      tokenCount?: number
      timestamp: string
    }
  | {
      type: 'CUSTOM'
      name: 'ORCHESTRATOR_STATUS'
      value: {
        status: string
        detail?: string
      }
      timestamp: string
    }
  | {
      type: 'CUSTOM'
      name: 'REASONING_DELTA'
      value: {
        messageId: string
        botId: string
        delta: string
      }
      timestamp: string
    }
  | {
      type: 'CUSTOM'
      name: 'APPROVAL_REQUIRED'
      value: {
        approvalId: string
        roomId: string
        botId: string
        botName: string
        title: string
        rationale: string
        impact: string
        supervisorReason?: string
      }
      timestamp: string
    }
  | {
      type: 'RUN_FINISHED'
      threadId: string
      runId: string
      reason: string
      turnsCompleted: number
      limitReached?: boolean
      /** Queued messages the run ended without reading. */
      unreadQueuedMessageIds?: string[]
      timestamp: string
    }
  | {
      type: 'RUN_ERROR'
      message: string
      threadId: string
      unreadQueuedMessageIds?: string[]
      timestamp: string
    }
  | {
      type: 'TOOL_CALL_START'
      toolCallId: string
      toolCallName: string
      parentMessageId: string
      timestamp: string
    }
  | {
      type: 'TOOL_CALL_END'
      toolCallId: string
      toolCallName: string
      parentMessageId: string
      status?: 'done' | 'failed' | 'refused'
      error?: string | null
      arguments?: string | null
      argumentsTruncated?: boolean
      durationMs?: number | null
      timestamp: string
    }

export interface AuditEntryResponse {
  id: string
  createdAt: string
  action: string
  chatRoomId: string | null
  runId: string | null
  botName: string | null
  target: string
  outcome: string
  detail: string
  actor: string | null
  osUser: string | null
  clientIp: string | null
  /** Label of the device token that made the request; null for the owner token and for background work (issue 1007). */
  deviceLabel?: string | null
}

export type DeviceTokenStatus = 'active' | 'expired' | 'revoked'

export interface DeviceTokenInfo {
  id: string
  label: string
  createdAt: string
  lastUsedAt: string | null
  expiresAt: string | null
  revokedAt: string | null
  status: DeviceTokenStatus
}

export interface CreatedDeviceToken {
  info: DeviceTokenInfo
  /** The token itself, returned once. The server keeps only its hash. */
  token: string
  auditRecorded: boolean
}

export interface CredentialInfo {
  kind: 'owner' | 'device'
  label: string | null
}

export interface SettingsExportBundle {
  schemaVersion: number
  exportedAt: string
  includesSecrets: boolean
  endpoints: unknown[]
  plugins: unknown[]
  bots: unknown[]
  rooms: unknown[]
}

export interface ImportChange {
  create: number
  update: number
  remove: number
}

export interface SettingsImportPreview {
  mode: 'merge' | 'replace'
  endpoints: ImportChange
  plugins: ImportChange
  bots: ImportChange
  rooms: ImportChange
  /** Items left without a usable credential, such as 'endpoint: name' (issue 393). */
  credentialsMissing?: string[]
}

export interface SettingsImportResult {
  endpointsImported: number
  pluginsImported: number
  botsImported: number
  roomsImported: number
}

export interface WikiPageSummary {
  path: string
  title: string
  createdAt: string
  updatedAt: string
  lastOpenedAt: string | null
}

export interface WikiLink {
  target: string
  alias: string | null
  path: string | null
  isBroken: boolean
}

export interface WikiPage extends WikiPageSummary {
  content: string
  links: WikiLink[]
}

export interface WikiWorkspace {
  pages: WikiPageSummary[]
  recent: WikiPageSummary[]
}

export interface WikiRenameResult {
  page: WikiPage
  rewrittenBacklinks: WikiPageSummary[]
}

export type SystemDoctorStatus = 'ok' | 'warn' | 'error'

export interface SystemDoctorCheck {
  id: string
  category: string
  name: string
  status: SystemDoctorStatus
  message: string
}

export interface SystemDoctorReport {
  status: SystemDoctorStatus
  checkedAt: string
  checks: SystemDoctorCheck[]
}

export interface SystemAbout {
  name: string
  version: string
  commit: string | null
  license: string
}

export interface AppSettings {
  keepAwakeEnabled: boolean
  /** App-wide automation master switch (`Automation:Enabled`); read-only, it has no runtime writer (#576). */
  automationEnabled: boolean
  /**
   * Configuration keys an administrator pinned against this user, so the settings UI renders them as managed (#830).
   * Always present on the wire (the backend answers `[]` when nothing is locked), optional here so a consumer that
   * predates the field, or a mocked response in a test, still type-checks.
   */
  lockedKeys?: string[]
  /**
   * The approval floor a bot run is actually clamped to, or null when this install sets no floor at all. Null is a
   * different answer from `'None'`: the first restricts nothing, the second was deliberately set to restrict nothing
   * (#881), so the dropdown must not render any choice as unavailable for either.
   */
  approvalEffectiveMinimumPolicy?: ApprovalPolicy | null
  /**
   * The MCP commands the organization allows, or null when this install does not lock the allowlist (#930). The
   * distinction matters and is the backend's, not a guess: null restricts nothing, while `[]` refuses every stdio
   * command. Kept optional so a response predating the field still type-checks, like `lockedKeys` above.
   */
  mcpAllowedCommands?: string[] | null
  /**
   * Whether this install also refuses MCP endpoints on loopback or private addresses (#942). Derived server-side
   * from the resolver that decides enforcement, never from a client guess: the sentence in the plugin editor and the
   * 400 from the save endpoint must come from one answer. False wherever no command list is locked.
   */
  mcpEgressRestricted?: boolean
}

export interface ChatBridgeSettings {
  enabled: boolean
  writeEnabled: boolean
  tokenConfigured: boolean
  secretUnreadable: boolean
  boundRoomId?: string | null
  allowedChatIds: number[]
  allowedRoomIds: string[]
  pairingCodeActive: boolean
  /**
   * Change signal for `allowedChatIds` only (#977). Send it back with an edited list so a chat paired after this
   * read turns the save into a 409 instead of a silent deletion; it does not cover the rest of the resource.
   */
  allowedChatIdsTag: string
}

export interface ChatBridgePairingCode {
  code: string
  expiresAt: string
}

export interface MetricPart {
  label: string
  value: number
}

export interface MetricRow {
  name: string
  kind: 'counter' | 'histogram'
  total: number
  sum: number | null
  parts: MetricPart[]
}

export interface MetricsSnapshot {
  startedAt: string
  metrics: MetricRow[]
}

export interface RequestTrace {
  startedAt: string
  method: string
  path: string
  statusCode: number | null
  durationMs: number
  traceId: string
}

export interface LogEntry {
  timestamp: string
  level: string
  category: string
  message: string
}

export interface LogsResponse {
  available: boolean
  entries: LogEntry[]
}

/** One bucket of the latency trend; the percentiles are null when the bucket held no request. */
export interface LatencyPoint {
  bucketStart: string
  count: number
  p50: number | null
  p95: number | null
}

export interface LatencySeriesResponse {
  from: string
  to: string
  bucketMs: number
  oldest: string | null
  /** True when the retained samples start after `from`, so the window is only partly covered. */
  partial: boolean
  points: LatencyPoint[]
}
