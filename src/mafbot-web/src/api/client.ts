import type {
  BotResponse,
  BotUpsertRequest,
  ChatMessageResponse,
  DiscoverModelsResponse,
  LlmEndpointResponse,
  LlmEndpointUpsertRequest,
  LlmProviderDescriptor,
  PendingApprovalResponse,
  PluginResponse,
  PluginUpsertRequest,
  ResolveApprovalRequest,
  ResolveApprovalResponse,
  RoomResponse,
  RoomUpsertRequest,
  SettingsExportBundle,
  SettingsImportResult,
} from '../types/api'

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? ''

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const signal =
    init?.signal ??
    (typeof AbortSignal !== 'undefined' && 'timeout' in AbortSignal
      ? AbortSignal.timeout(30_000)
      : undefined)

  const response = await fetch(`${API_BASE}${path}`, {
    ...init,
    signal,
    headers: {
      'Content-Type': 'application/json',
      ...(init?.headers ?? {}),
    },
  })

  if (!response.ok) {
    let errorMessage = `HTTP ${response.status}`
    try {
      const data = (await response.json()) as { error?: string; detail?: string; title?: string }
      errorMessage = data.error ?? data.detail ?? data.title ?? errorMessage
    } catch {
      // Ignore JSON parse failures on non-JSON error responses.
    }
    throw new Error(errorMessage)
  }

  if (response.status === 204) {
    return undefined as T
  }

  return (await response.json()) as T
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

export function deleteRoom(roomId: string): Promise<void> {
  return requestJson<void>(`/api/rooms/${roomId}`, {
    method: 'DELETE',
  })
}

export function clearRoomMessages(roomId: string): Promise<void> {
  return requestJson<void>(`/api/rooms/${roomId}/messages`, {
    method: 'DELETE',
  })
}

export function updateRoomBots(roomId: string, botIds: string[]): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}/bots`, {
    method: 'PUT',
    body: JSON.stringify({ botIds }),
  })
}

export function updateRoomPlugins(roomId: string, pluginIds: string[]): Promise<RoomResponse> {
  return requestJson<RoomResponse>(`/api/rooms/${roomId}/plugins`, {
    method: 'PUT',
    body: JSON.stringify({ pluginIds }),
  })
}

export function fetchRoomMessages(roomId: string, signal?: AbortSignal): Promise<ChatMessageResponse[]> {
  return requestJson<ChatMessageResponse[]>(`/api/rooms/${roomId}/messages`, { signal })
}

export function fetchRoomApprovals(
  roomId: string,
  status?: string,
  signal?: AbortSignal,
): Promise<PendingApprovalResponse[]> {
  const query = status ? `?status=${encodeURIComponent(status)}` : ''
  return requestJson<PendingApprovalResponse[]>(`/api/rooms/${roomId}/approvals${query}`, { signal })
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

export function fetchRoomRunStatus(roomId: string): Promise<{ isRunning: boolean }> {
  return requestJson<{ isRunning: boolean }>(`/api/rooms/${roomId}/status`)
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

export async function openRoomChatStream(
  roomId: string,
  message: string,
  signal: AbortSignal,
): Promise<Response> {
  const response = await fetch(`${API_BASE}/api/rooms/${roomId}/chat`, {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'text/event-stream',
    },
    body: JSON.stringify({ message }),
    signal,
  })

  if (!response.ok) {
    let errorMessage = `HTTP ${response.status}`
    try {
      const data = (await response.json()) as { error?: string }
      errorMessage = data.error ?? errorMessage
    } catch {
      // Ignore JSON parse failures.
    }
    throw new Error(errorMessage)
  }

  return response
}
