import type { BotResponse, RoomResponse } from '../../types/api'

// What the room form edits, and how a stored room becomes that form. Pure helpers, kept apart from the tab (issue 988).

export function parsePluginBindings(raw?: string): string[] {
  if (!raw) return []
  try {
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? parsed.map(String) : []
  } catch {
    return []
  }
}

export interface RoomFormState {
  name: string
  maxConsecutiveTurns: number
  /** Empty = inherit the endpoint or global budget, 0 = unlimited. */
  maxTokensPerRun: string
  mentionOnly: boolean
  rules: string
  projectContext: string
  allowedFoldersText: string
  botIds: string[]
  pluginIds: string[]
  modelIdOverride: string
  botModelIdOverrides: Record<string, string>
}

export function emptyRoomForm(defaultBots: BotResponse[]): RoomFormState {
  return {
    name: '',
    maxConsecutiveTurns: 50,
    maxTokensPerRun: '',
    mentionOnly: false,
    rules: '',
    projectContext: '',
    allowedFoldersText: '',
    botIds: defaultBots.filter((b) => b.isEnabled).map((b) => b.id),
    pluginIds: [],
    modelIdOverride: '',
    botModelIdOverrides: {},
  }
}

export function roomToForm(room: RoomResponse): RoomFormState {
  return {
    name: room.name,
    maxConsecutiveTurns: room.maxConsecutiveTurns,
    maxTokensPerRun: room.maxTokensPerRun === null || room.maxTokensPerRun === undefined ? '' : String(room.maxTokensPerRun),
    mentionOnly: room.mentionOnly ?? false,
    rules: room.rules ?? '',
    projectContext: room.projectContext ?? '',
    allowedFoldersText: parsePluginBindings(room.allowedFoldersJson).join('\n'),
    botIds: room.bots.map((b) => b.id),
    pluginIds: parsePluginBindings(room.pluginBindingsJson),
    modelIdOverride: room.modelIdOverride ?? '',
    botModelIdOverrides: Object.fromEntries(
      room.bots.filter((b) => b.modelIdOverride).map((b) => [b.id, b.modelIdOverride as string]),
    ),
  }
}
