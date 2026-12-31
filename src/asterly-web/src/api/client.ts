import type {
  AppSettings,
  ChatBridgeSettings,
  ChatBridgePairingCode,
  FolderBrowseResponse,
  RoomAutomationRequest,
  RoomAutomationResponse,
  RoomAutomationState,
  RoomIndexStatus,
  BotResponse,
  AgentSkillsResponse,
  BotSkillCatalog,
  BotUpsertRequest,
  AuditEntryResponse,
  ChatMessageResponse,
  DiscoverModelsResponse,
  LlmEndpointResponse,
  LlmEndpointUpsertRequest,
  LlmProviderDescriptor,
  PendingApprovalResponse,
  PluginResponse,
  PluginUpsertRequest,
  PluginUsageResponse,
  ResolveApprovalRequest,
  ResolveApprovalResponse,
  RoomUpsertRequest,
  RoomResponse,
  SettingsExportBundle,
  SettingsImportPreview,
  SettingsImportResult,
  SystemAbout,
  CreatedDeviceToken,
  CredentialInfo,
  DeviceTokenInfo,
  SystemDoctorReport,
  LogsResponse,
  MetricsSnapshot,
  RequestTrace,
  LatencySeriesResponse,
  WikiPage,
  WikiPageSummary,
  WikiRenameResult,
  WikiWorkspace,
} from '../types/api'

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? ''

/** Dispatched on window when the API answers 401: the access cookie is missing or expired. */
export const AUTH_REQUIRED_EVENT = 'asterly:auth-required'

/** Why the server refused to change a queued message, so the UI never has to match on the wording (issue 553). */
export type QueuedMessageConflictReason = 'changed' | 'already-read' | 'not-queued'

/** An HTTP error answer from the API; `status` lets callers react to e.g. 409 (room busy). */
export class ApiError extends Error {
  readonly status: number
  /** Machine-readable 409 reason, when the endpoint sends one. */
  readonly reason?: string

  constructor(message: string, status: number, reason?: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.reason = reason
  }
}

/** The request never got an HTTP answer: the backend is stopped or unreachable. */
export class BackendUnreachableError extends Error {
  constructor() {
    super('Cannot reach the Asterly backend. Check that it is running; retrying automatically.')
    this.name = 'BackendUnreachableError'
  }
}

/** fetch that turns network failures (not aborts or timeouts) into {@link BackendUnreachableError}. */
async function fetchOrUnreachable(input: string, init: RequestInit): Promise<Response> {
  try {
    return await fetch(input, init)
  } catch (err) {
    if (err instanceof TypeError) {
      throw new BackendUnreachableError()
    }
    throw err
  }
}

async function toApiError(response: Response): Promise<Error> {
  let errorMessage = `HTTP ${response.status}`
  let reason: string | undefined
  try {
    const data = (await response.json()) as { error?: string; detail?: string; title?: string; reason?: string }
    errorMessage = data.error ?? data.detail ?? data.title ?? errorMessage
    reason = typeof data.reason === 'string' ? data.reason : undefined
  } catch {
    // Ignore JSON parse failures on non-JSON error responses.
  }

  if (response.status === 429 && errorMessage === 'HTTP 429') {
    const retryAfter = response.headers.get('Retry-After')
    errorMessage = retryAfter ? `Too many requests. Retry in ${retryAfter} s.` : 'Too many requests. Try again shortly.'
  }

  if (response.status === 401 && typeof window !== 'undefined') {
    window.dispatchEvent(new Event(AUTH_REQUIRED_EVENT))
  }

  return new ApiError(errorMessage, response.status, reason)
}

/** Like {@link requestJson} but also hands back the response's ETag, which names the state the body describes. */
async function requestWithMeta<T>(path: string, init?: RequestInit): Promise<{ data: T; etag: string | null }> {
  const signal =
    init?.signal ??
    (typeof AbortSignal !== 'undefined' && 'timeout' in AbortSignal
      ? AbortSignal.timeout(30_000)
      : undefined)

  const response = await fetchOrUnreachable(`${API_BASE}${path}`, {
    ...init,
    signal,
    credentials: 'include',
    headers: {
      'Content-Type': 'application/json',
      ...(init?.headers ?? {}),
    },
  })

  if (!response.ok) {
    throw await toApiError(response)
  }

  const etag = response.headers.get('ETag')
  if (response.status === 204) {
    return { data: undefined as T, etag }
  }

  return { data: (await response.json()) as T, etag }
}

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  return (await requestWithMeta<T>(path, init)).data
}

export function fetchRooms(): Promise<RoomResponse[]> {
  return requestJson<RoomResponse[]>('/api/rooms')
}

export function createRoom(request: RoomUpsertRequest): Promise<RoomResponse> {
  return requestJson<RoomResponse>('/api/rooms', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export function openDirectRoom(botId: string): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/direct/${botId}`, {
    method: 'POST',
  })
}

export function updateRoom(roomId: string, request: RoomUpsertRequest): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}`, {
    method: 'PUT',
    body: JSON.stringify(request),
  })
}

export function updateRoomTurboMode(roomId: string, enabled: boolean): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}/turbo-mode`, {
    method: 'PUT',
    body: JSON.stringify({ enabled }),
  })
}

export async function getRoomAutomation(roomId: string): Promise<RoomAutomationState> {
  const { data, etag } = await requestWithMeta<RoomAutomationResponse>(`/api/rooms/${roomId}/automation`)
  return { ...data, etag: etag ?? '' }
}

/**
 * Saves the automation. `ifMatch` is the tag from the load the edit started from: the server refuses the write
 * with 409 when the state changed in between, so a save cannot silently undo another tab's change (issue 577).
 */
export async function updateRoomAutomation(
  roomId: string,
  request: RoomAutomationRequest,
  ifMatch?: string | null,
): Promise<RoomAutomationState> {
  const { data, etag } = await requestWithMeta<RoomAutomationResponse>(`/api/rooms/${roomId}/automation`, {
    method: 'PUT',
    ...(ifMatch ? { headers: { 'If-Match': ifMatch } } : {}),
    body: JSON.stringify(request),
  })
  return { ...data, etag: etag ?? '' }
}

export function archiveRoom(roomId: string, isArchived: boolean): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}/archive`, {
    method: 'PUT',
    body: JSON.stringify({ isArchived }),
  })
}

export function fetchAuditEntries(roomId: string): Promise<AuditEntryResponse[]> {
  return requestJson<AuditEntryResponse[]>(`/api/audit?roomId=${encodeURIComponent(roomId)}&limit=200`)
}

/**
 * What an erasure could not remove (#1071): the delete itself succeeded, but a backup copy
 * another program holds open still contains the erased text, so the UI has to say so. `undefined`
 * is the 204 answer - no listed copy survived, which is the normal case.
 */
export interface RoomErasureResult {
  backupCopiesKept: number
}

export function deleteRoom(roomId: string, backupCopyNames?: string[]): Promise<RoomErasureResult | undefined> {
  return requestJson<RoomErasureResult | undefined>(`/api/rooms/${roomId}`, {
    method: 'DELETE',
    ...(backupCopyNames?.length ? { body: JSON.stringify({ backupCopyNames }) } : {}),
  })
}

export function clearRoomMessages(roomId: string, backupCopyNames?: string[]): Promise<RoomErasureResult | undefined> {
  return requestJson<RoomErasureResult | undefined>(`/api/rooms/${roomId}/messages`, {
    method: 'DELETE',
    ...(backupCopyNames?.length ? { body: JSON.stringify({ backupCopyNames }) } : {}),
  })
}

/** The backup copies that still hold what a delete would erase (#598): file names inside the server's own backup folder, never paths or content. */
export interface BackupCopiesReport {
  count: number
  newestUtc: number | null
  names: string[]
}

export function fetchBackupCopies(): Promise<BackupCopiesReport> {
  return requestJson<BackupCopiesReport>('/api/rooms/backups')
}

/** A supplied `botModelIdOverrides` map replaces every per-bot override; omit it to keep them. */
export function updateRoomBots(
  roomId: string,
  botIds: string[],
  botModelIdOverrides?: Record<string, string>,
): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}/bots`, {
    method: 'PUT',
    body: JSON.stringify({ botIds, botModelIdOverrides }),
  })
}

export function getRoomIndexStatus(roomId: string): Promise<RoomIndexStatus> {
  return requestJson<RoomIndexStatus>(`/api/rooms/${roomId}/index`)
}

export function refreshRoomIndex(roomId: string): Promise<RoomIndexStatus> {
  return requestJson<RoomIndexStatus>(`/api/rooms/${roomId}/index`, {
    method: 'POST',
  })
}

export function browseFolders(path?: string): Promise<FolderBrowseResponse> {
  const query = path ? `?path=${encodeURIComponent(path)}` : ''
  return requestJson<FolderBrowseResponse>(`/api/rooms/browse-folders${query}`)
}

export function updateRoomPlugins(roomId: string, pluginIds: string[]): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}/plugins`, {
    method: 'PUT',
    body: JSON.stringify({ pluginIds }),
  })
}

export function fetchRoomMessages(
  roomId: string,
  signal?: AbortSignal,
  page?: { limit: number; before?: string },
): Promise<ChatMessageResponse[]> {
  const query = page
    ? `?limit=${page.limit}${page.before ? `&before=${encodeURIComponent(page.before)}` : ''}`
    : ''
  return requestJson<ChatMessageResponse[]>(`/api/rooms/${roomId}/messages${query}`, { signal })
}

export function fetchRoomApprovals(
  roomId: string,
  status?: string,
  signal?: AbortSignal,
): Promise<PendingApprovalResponse[]> {
  const query = status ? `?status=${encodeURIComponent(status)}` : ''
  return requestJson<PendingApprovalResponse[]>(`/api/rooms/${roomId}/approvals${query}`, { signal })
}

/** Approvals across all rooms, oldest first. */
export function fetchApprovals(status?: string, signal?: AbortSignal): Promise<PendingApprovalResponse[]> {
  const query = status ? `?status=${encodeURIComponent(status)}` : ''
  return requestJson<PendingApprovalResponse[]>(`/api/approvals${query}`, { signal })
}

export function fetchAgentSkills(): Promise<AgentSkillsResponse> {
  return requestJson<AgentSkillsResponse>('/api/skills')
}

export function fetchBotSkills(): Promise<BotSkillCatalog> {
  return requestJson<BotSkillCatalog>('/api/bots/skills')
}

export function fetchBots(): Promise<BotResponse[]> {
  return requestJson<BotResponse[]>('/api/bots')
}

export function createBot(request: BotUpsertRequest): Promise<BotResponse> {
  return requestJson<BotResponse>('/api/bots', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export function updateBot(botId: string, request: BotUpsertRequest): Promise<BotResponse> {
  return requestJson<BotResponse>(`/api/bots/${botId}`, {
    method: 'PUT',
    body: JSON.stringify(request),
  })
}

export function deleteBot(botId: string): Promise<void> {
  return requestJson<void>(`/api/bots/${botId}`, {
    method: 'DELETE',
  })
}

export function fetchEndpointProviders(): Promise<LlmProviderDescriptor[]> {
  return requestJson<LlmProviderDescriptor[]>('/api/endpoints/providers')
}

export function exportSettingsBundle(includeSecrets = false): Promise<SettingsExportBundle> {
  return requestJson<SettingsExportBundle>(
    `/api/settings/export?includeSecrets=${includeSecrets ? 'true' : 'false'}`,
  )
}

export function previewSettingsImport(
  bundle: SettingsExportBundle,
  mode: 'merge' | 'replace' = 'merge',
): Promise<SettingsImportPreview> {
  return requestJson<SettingsImportPreview>('/api/settings/import/preview', {
    method: 'POST',
    body: JSON.stringify({ bundle, mode }),
  })
}

export function importSettingsBundle(
  bundle: SettingsExportBundle,
  mode: 'merge' | 'replace' = 'merge',
): Promise<SettingsImportResult> {
  return requestJson<SettingsImportResult>('/api/settings/import', {
    method: 'POST',
    body: JSON.stringify({ bundle, mode }),
  })
}

export function fetchEndpoints(): Promise<LlmEndpointResponse[]> {
  return requestJson<LlmEndpointResponse[]>('/api/endpoints')
}

export function createEndpoint(request: LlmEndpointUpsertRequest): Promise<LlmEndpointResponse> {
  return requestJson<LlmEndpointResponse>('/api/endpoints', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export function updateEndpoint(
  endpointId: string,
  request: LlmEndpointUpsertRequest,
): Promise<LlmEndpointResponse> {
  return requestJson<LlmEndpointResponse>(`/api/endpoints/${endpointId}`, {
    method: 'PUT',
    body: JSON.stringify(request),
  })
}

export function deleteEndpoint(endpointId: string): Promise<void> {
  return requestJson<void>(`/api/endpoints/${endpointId}`, {
    method: 'DELETE',
  })
}

export function discoverEndpointModels(endpointId: string): Promise<DiscoverModelsResponse> {
  return requestJson<DiscoverModelsResponse>(`/api/endpoints/${endpointId}/discover-models`, {
    method: 'POST',
  })
}

/** Runs the server-side diagnostics; slow (probes endpoints and plugins), so callers trigger it on demand. */
export function fetchSystemDoctor(): Promise<SystemDoctorReport> {
  return requestJson<SystemDoctorReport>('/api/system/doctor', { signal: AbortSignal.timeout(60_000) })
}

/** Product name, version, commit and license of the running build; no machine or user data. */
export function fetchSystemAbout(): Promise<SystemAbout> {
  return requestJson<SystemAbout>('/api/system/about')
}

/** Which credential this browser is signed in with: the owner token or a device token (issue 1007). */
export function fetchCredential(): Promise<CredentialInfo> {
  return requestJson<CredentialInfo>('/api/system/credential')
}

export async function fetchDeviceTokens(): Promise<DeviceTokenInfo[]> {
  return (await requestJson<{ tokens: DeviceTokenInfo[] }>('/api/system/access-tokens')).tokens
}

export function createDeviceToken(label: string, expiresAt: string | null): Promise<CreatedDeviceToken> {
  return requestJson<CreatedDeviceToken>('/api/system/access-tokens', {
    method: 'POST',
    body: JSON.stringify({ label, expiresAt }),
  })
}

export function revokeDeviceToken(id: string): Promise<void> {
  return requestJson<void>(`/api/system/access-tokens/${id}`, { method: 'DELETE' })
}

export function fetchPlugins(): Promise<PluginResponse[]> {
  return requestJson<PluginResponse[]>('/api/plugins')
}

export function createPlugin(request: PluginUpsertRequest): Promise<PluginResponse> {
  return requestJson<PluginResponse>('/api/plugins', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export function updatePlugin(
  pluginId: string,
  request: PluginUpsertRequest,
): Promise<PluginResponse> {
  return requestJson<PluginResponse>(`/api/plugins/${pluginId}`, {
    method: 'PUT',
    body: JSON.stringify(request),
  })
}

export function deletePlugin(pluginId: string): Promise<void> {
  return requestJson<void>(`/api/plugins/${pluginId}`, {
    method: 'DELETE',
  })
}

export function testPlugin(pluginId: string): Promise<{ ok: boolean; message: string }> {
  return requestJson<{ ok: boolean; message: string }>(`/api/plugins/${pluginId}/test`, {
    method: 'POST',
  })
}

export function stopRoomRun(roomId: string): Promise<{ cancelled: boolean }> {
  return requestJson<{ cancelled: boolean }>(`/api/rooms/${roomId}/stop`, {
    method: 'POST',
  })
}

export interface ActiveTurn {
  messageId: string
  botId: string
  botName: string
  avatarIcon?: string
  avatarColor?: string
  content: string
  toolCalls: { id: string; name: string; status: string }[]
  startedAt: string
}

export interface RoomRunStatus {
  isRunning: boolean
  activeTurn?: ActiveTurn | null
}

export interface AuditExportFilters {
  format: 'csv' | 'json'
  /** yyyy-mm-dd (start of day, UTC) */
  from?: string
  /** yyyy-mm-dd (end of day, UTC) */
  to?: string
  actor?: string
}

export async function exportAuditLog(filters: AuditExportFilters): Promise<Blob> {
  const params = new URLSearchParams({ format: filters.format })
  if (filters.from) params.set('from', `${filters.from}T00:00:00Z`)
  if (filters.to) params.set('to', `${filters.to}T23:59:59Z`)
  if (filters.actor?.trim()) params.set('actor', filters.actor.trim())
  const response = await fetchOrUnreachable(`${API_BASE}/api/audit/export?${params}`, { credentials: 'include' })
  if (!response.ok) {
    throw await toApiError(response)
  }
  return response.blob()
}

/** Tool usage per plugin and per bot, read from the audit trail (issue 609). Filters match the export's. */
export function fetchPluginUsage(filters: { from?: string; to?: string } = {}): Promise<PluginUsageResponse> {
  const params = new URLSearchParams()
  if (filters.from) params.set('from', `${filters.from}T00:00:00Z`)
  if (filters.to) params.set('to', `${filters.to}T23:59:59Z`)
  const query = params.toString()
  return requestJson<PluginUsageResponse>(`/api/audit/plugin-usage${query ? `?${query}` : ''}`)
}

export async function downloadSupportBundle(): Promise<Blob> {
  const response = await fetchOrUnreachable(`${API_BASE}/api/system/support-bundle`, {
    credentials: 'include',
    signal: AbortSignal.timeout(90_000),
  })
  if (!response.ok) {
    throw await toApiError(response)
  }
  return response.blob()
}

export function fetchObservabilityMetrics(): Promise<MetricsSnapshot> {
  return requestJson<MetricsSnapshot>('/api/observability/metrics')
}

export function fetchObservabilityTraces(since: string): Promise<RequestTrace[]> {
  return requestJson<RequestTrace[]>(`/api/observability/traces?${new URLSearchParams({ since, limit: '100' })}`)
}

export function fetchObservabilityLogs(filters: {
  levels: string[]
  query: string
  since: string
  limit: number
}): Promise<LogsResponse> {
  const params = new URLSearchParams({ since: filters.since, limit: String(filters.limit) })
  if (filters.levels.length > 0) params.set('level', filters.levels.join(','))
  if (filters.query.trim()) params.set('q', filters.query.trim())
  return requestJson<LogsResponse>(`/api/observability/logs?${params}`)
}

/** Latency percentiles bucketed over the selected window; `until` lets tests pin the clock. */
export function fetchObservabilitySeries(since: string, until?: string): Promise<LatencySeriesResponse> {
  const params = new URLSearchParams({ since })
  if (until) params.set('until', until)
  return requestJson<LatencySeriesResponse>(`/api/observability/series?${params}`)
}

export function fetchRoomRunStatus(roomId: string): Promise<RoomRunStatus> {
  return requestJson<RoomRunStatus>(`/api/rooms/${roomId}/status`)
}

export function resolveApproval(
  approvalId: string,
  request: ResolveApprovalRequest,
): Promise<ResolveApprovalResponse> {
  return requestJson<ResolveApprovalResponse>(`/api/approvals/${approvalId}/resolve`, {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export function fetchWikiWorkspace(): Promise<WikiWorkspace> {
  return requestJson<WikiWorkspace>('/api/wiki')
}

export function fetchWikiPage(path: string): Promise<WikiPage> {
  return requestJson<WikiPage>(`/api/wiki/page?path=${encodeURIComponent(path)}`)
}

export function createWikiPage(request: { path: string; title: string; content: string }): Promise<WikiPage> {
  return requestJson<WikiPage>('/api/wiki/pages', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export function updateWikiPage(
  path: string,
  request: { title: string; content: string },
): Promise<WikiPage> {
  return requestJson<WikiPage>(`/api/wiki/page?path=${encodeURIComponent(path)}`, {
    method: 'PUT',
    body: JSON.stringify(request),
  })
}

export function searchWikiPages(query: string): Promise<WikiPageSummary[]> {
  return requestJson<WikiPageSummary[]>(`/api/wiki/search?q=${encodeURIComponent(query)}`)
}

export function suggestWikiPages(query: string): Promise<WikiPageSummary[]> {
  return requestJson<WikiPageSummary[]>(`/api/wiki/suggest?q=${encodeURIComponent(query)}`)
}

export function fetchWikiBacklinks(path: string): Promise<WikiPageSummary[]> {
  return requestJson<WikiPageSummary[]>(`/api/wiki/backlinks?path=${encodeURIComponent(path)}`)
}

export function renameWikiPage(
  oldPath: string,
  newPath: string,
  newTitle: string,
): Promise<WikiRenameResult> {
  return requestJson<WikiRenameResult>('/api/wiki/rename', {
    method: 'POST',
    body: JSON.stringify({ oldPath, newPath, newTitle }),
  })
}

export function deleteWikiPage(path: string): Promise<{ orphanedBacklinks: WikiPageSummary[] }> {
  return requestJson<{ orphanedBacklinks: WikiPageSummary[] }>(
    `/api/wiki/page?path=${encodeURIComponent(path)}&confirm=true`,
    { method: 'DELETE' },
  )
}

export async function openRoomChatStream(
  roomId: string,
  message: string,
  signal: AbortSignal,
  replaceActiveRun = false,
): Promise<Response> {
  const response = await fetchOrUnreachable(`${API_BASE}/api/rooms/${roomId}/chat`, {
    method: 'POST',
    credentials: 'include',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'text/event-stream',
    },
    body: JSON.stringify({ message, replaceActiveRun }),
    signal,
  })

  if (!response.ok) {
    throw await toApiError(response)
  }

  return response
}

/** Stores a message for the run already active in the room; the server hands it to the bots at the next turn. */
export async function queueRoomMessage(
  roomId: string,
  message: string,
): Promise<{ queued: boolean; messageId: string; response?: Response }> {
  const response = await fetchOrUnreachable(`${API_BASE}/api/rooms/${roomId}/chat`, {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ message }),
  })
  if (!response.ok) {
    throw await toApiError(response)
  }
  if (response.status !== 202) {
    // The run ended before the message arrived and the server started a new one: hand its stream to the caller,
    // which shows the message and follows that run (issue 398).
    return { queued: false, messageId: '', response }
  }
  return (await response.json()) as { queued: boolean; messageId: string }
}

/**
 * Rewrites a message the run has not read yet. `expectedContent` is the text shown when the row was loaded, so a
 * stale tab cannot silently overwrite a change it never saw: a mismatch throws ApiError(409, reason 'changed').
 */
export function editQueuedMessage(
  roomId: string,
  messageId: string,
  content: string,
  expectedContent: string,
): Promise<void> {
  return requestJson<void>(`/api/rooms/${roomId}/messages/${messageId}`, {
    method: 'PATCH',
    body: JSON.stringify({ content, expectedContent }),
  })
}

/** Drops a message the run has not read yet, so it never reaches the bots and is not listed as undelivered. */
export function deleteQueuedMessage(roomId: string, messageId: string): Promise<void> {
  return requestJson<void>(`/api/rooms/${roomId}/messages/${messageId}`, { method: 'DELETE' })
}

export function fetchAppSettings(): Promise<AppSettings> {
  return requestJson<AppSettings>('/api/app-settings')
}

/** PUT body: `automationEnabled` is read-only, so it is not part of what a caller may send (#576). */
export function updateAppSettings(settings: Pick<AppSettings, 'keepAwakeEnabled'>): Promise<AppSettings> {
  return requestJson<AppSettings>('/api/app-settings', {
    method: 'PUT',
    body: JSON.stringify(settings),
  })
}

export function fetchChatBridgeSettings(): Promise<ChatBridgeSettings> {
  return requestJson<ChatBridgeSettings>('/api/chat-bridge/telegram')
}

export function updateChatBridgeSettings(settings: {
  enabled: boolean
  writeEnabled: boolean
  botToken?: string | null
  boundRoomId?: string | null
  allowedChatIds?: number[]
  allowedRoomIds?: string[]
  allowedChatIdsTag?: string
}): Promise<ChatBridgeSettings> {
  return requestJson<ChatBridgeSettings>('/api/chat-bridge/telegram', {
    method: 'PUT',
    body: JSON.stringify(settings),
  })
}

export function createChatBridgePairingCode(): Promise<ChatBridgePairingCode> {
  return requestJson<ChatBridgePairingCode>('/api/chat-bridge/telegram/pairing-code', {
    method: 'POST',
  })
}
