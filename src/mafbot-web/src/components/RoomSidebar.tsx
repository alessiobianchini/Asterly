import { useState, type FormEvent } from 'react'
import { Hash, Pencil, Plug, Plus, Trash2 } from 'lucide-react'
import type { BotResponse, PluginResponse, RoomResponse } from '../types/api'
import { BotAvatar } from './BotAvatar'

function parsePluginBindings(raw?: string): Set<string> {
  if (!raw) return new Set()
  try {
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? new Set(parsed.map(String)) : new Set()
  } catch {
    return new Set()
  }
}

export interface RoomSidebarProps {
  rooms: RoomResponse[]
  activeRoomId: string | null
  allBots: BotResponse[]
  allPlugins?: PluginResponse[]
  onSelectRoom: (roomId: string) => void
  onCreateRoom: (name: string) => Promise<void>
  onCreateSquadRoom?: () => Promise<void>
  onRenameRoom: (roomId: string, name: string, maxConsecutiveTurns?: number) => Promise<void>
  onDeleteRoom: (roomId: string) => Promise<void>
  onToggleRoomBot: (roomId: string, botId: string) => Promise<void>
  onToggleRoomPlugin?: (roomId: string, pluginId: string) => Promise<void>
}

export function RoomSidebar({
  rooms,
  activeRoomId,
  allBots,
  allPlugins = [],
  onSelectRoom,
  onCreateRoom,
  onCreateSquadRoom,
  onRenameRoom,
  onDeleteRoom,
  onToggleRoomBot,
  onToggleRoomPlugin,
}: RoomSidebarProps) {
  const [newRoomName, setNewRoomName] = useState('')
  const [isCreating, setIsCreating] = useState(false)
  const [editingRoomId, setEditingRoomId] = useState<string | null>(null)
  const [editingName, setEditingName] = useState('')
  const [editingMaxTurns, setEditingMaxTurns] = useState(6)

  const activeRoom = rooms.find((r) => r.id === activeRoomId) ?? null
  const activeRoomBotIds = new Set(activeRoom?.bots.map((b) => b.id) ?? [])
  const activeRoomPluginIds = parsePluginBindings(activeRoom?.pluginBindingsJson)

  async function handleCreateSubmit(e: FormEvent) {
    e.preventDefault()
    const trimmed = newRoomName.trim()
    if (!trimmed) return
    await onCreateRoom(trimmed)
    setNewRoomName('')
    setIsCreating(false)
  }

  async function handleRenameSubmit(e: FormEvent, roomId: string) {
    e.preventDefault()
    const trimmed = editingName.trim()
    if (!trimmed) return
    const clampedTurns = Math.min(20, Math.max(1, Number(editingMaxTurns) || 6))
    await onRenameRoom(roomId, trimmed, clampedTurns)
    setEditingRoomId(null)
  }

  return (
    <aside className="flex w-72 shrink-0 flex-col border-r border-slate-200 bg-slate-50">
      <div className="flex items-center justify-between border-b border-slate-200 px-4 py-3">
        <span className="text-xs font-semibold uppercase tracking-wider text-slate-500">
          Rooms
        </span>
        <div className="flex items-center gap-1">
          {onCreateSquadRoom && (
            <button
              type="button"
              onClick={() => void onCreateSquadRoom()}
              className="rounded-md px-2 py-1 text-xs font-medium text-emerald-700 hover:bg-emerald-50"
              title="Create Delivery Squad Room"
            >
              + Squad
            </button>
          )}
          <button
            type="button"
            onClick={() => setIsCreating((prev) => !prev)}
            className="inline-flex items-center gap-1 rounded-md px-2 py-1 text-xs font-medium text-indigo-600 hover:bg-indigo-50"
            title="New Room"
          >
            <Plus className="h-3.5 w-3.5" />
            New
          </button>
        </div>
      </div>

      {isCreating && (
        <form onSubmit={handleCreateSubmit} className="border-b border-slate-200 p-3">
          <div className="flex gap-1.5">
            <input
              type="text"
              value={newRoomName}
              onChange={(e) => setNewRoomName(e.target.value)}
              placeholder="#room-name"
              autoFocus
              className="min-w-0 flex-1 rounded-md border border-slate-300 bg-white px-2.5 py-1 text-xs text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
            <button
              type="submit"
              className="rounded-md bg-indigo-600 px-2.5 py-1 text-xs font-medium text-white hover:bg-indigo-700"
            >
              Add
            </button>
          </div>
        </form>
      )}

      <nav className="flex-1 space-y-0.5 overflow-y-auto p-2" aria-label="Chat rooms">
        {rooms.map((room) => {
          const isActive = room.id === activeRoomId
          const isEditing = editingRoomId === room.id

          if (isEditing) {
            return (
              <form
                key={room.id}
                onSubmit={(e) => handleRenameSubmit(e, room.id)}
                className="flex items-center gap-1 px-2 py-1"
              >
                <input
                  type="text"
                  value={editingName}
                  onChange={(e) => setEditingName(e.target.value)}
                  autoFocus
                  className="min-w-0 flex-1 rounded border border-indigo-400 bg-white px-2 py-1 text-xs text-slate-900 focus:outline-none"
                />
                <input
                  type="number"
                  min={1}
                  max={20}
                  title="Max consecutive turns (1-20)"
                  aria-label="Max consecutive turns"
                  value={editingMaxTurns}
                  onChange={(e) => setEditingMaxTurns(Number(e.target.value))}
                  className="w-12 rounded border border-slate-300 bg-white px-1.5 py-1 text-xs text-slate-900 focus:outline-none"
                />
                <button
                  type="submit"
                  className="rounded bg-indigo-600 px-2 py-1 text-xs text-white"
                >
                  Save
                </button>
              </form>
            )
          }

          return (
            <div
              key={room.id}
              className={`group flex items-center justify-between rounded-lg px-2.5 py-2 text-sm transition-colors ${
                isActive
                  ? 'bg-indigo-50 font-medium text-indigo-700'
                  : 'text-slate-700 hover:bg-slate-100'
              }`}
            >
              <button
                type="button"
                onClick={() => onSelectRoom(room.id)}
                className="flex min-w-0 flex-1 items-center gap-2 text-left"
              >
                <Hash className="h-4 w-4 shrink-0 opacity-60" />
                <span className="truncate">{room.name.replace(/^#/, '')}</span>
              </button>
              <div className="flex items-center gap-0.5 opacity-0 transition-opacity group-hover:opacity-100 group-focus-within:opacity-100">
                <button
                  type="button"
                  onClick={() => {
                    setEditingRoomId(room.id)
                    setEditingName(room.name)
                    setEditingMaxTurns(room.maxConsecutiveTurns)
                  }}
                  className="rounded p-1 text-slate-400 hover:bg-slate-200 hover:text-slate-700"
                  title={`Rename ${room.name}`}
                  aria-label={`Rename ${room.name}`}
                >
                  <Pencil className="h-3 w-3" />
                </button>
                {rooms.length > 1 && (
                  <button
                    type="button"
                    onClick={() => onDeleteRoom(room.id)}
                    className="rounded p-1 text-slate-400 hover:bg-rose-100 hover:text-rose-600"
                    title={`Delete ${room.name}`}
                    aria-label={`Delete ${room.name}`}
                  >
                    <Trash2 className="h-3 w-3" />
                  </button>
                )}
              </div>
            </div>
          )
        })}
      </nav>

      {activeRoom && (
        <div className="border-t border-slate-200 p-3">
          <div className="mb-2 text-xs font-semibold uppercase tracking-wider text-slate-500">
            Room Bots
          </div>
          <div className="space-y-1.5">
            {allBots.map((bot) => {
              const isAssigned = activeRoomBotIds.has(bot.id)
              return (
                <label
                  key={bot.id}
                  className="flex cursor-pointer items-center justify-between gap-2 rounded-lg px-2 py-1.5 text-xs hover:bg-slate-100"
                >
                  <div className="flex min-w-0 items-center gap-2">
                    <BotAvatar
                      name={bot.name}
                      avatarIcon={bot.avatarIcon}
                      avatarColor={bot.avatarColor}
                      size="sm"
                    />
                    <span className="truncate font-medium text-slate-800">{bot.name}</span>
                    {!bot.isEnabled && (
                      <span className="rounded bg-slate-200 px-1 py-0.5 text-[10px] font-medium text-slate-500">
                        disabled
                      </span>
                    )}
                  </div>
                  <input
                    type="checkbox"
                    checked={isAssigned}
                    onChange={() => onToggleRoomBot(activeRoom.id, bot.id)}
                    className="h-3.5 w-3.5 rounded border-slate-300 text-indigo-600 focus:ring-indigo-500"
                  />
                </label>
              )
            })}
          </div>
        </div>
      )}

      {activeRoom && allPlugins.length > 0 && onToggleRoomPlugin && (
        <div className="border-t border-slate-200 p-3">
          <div className="mb-2 flex items-center gap-1.5 text-xs font-semibold uppercase tracking-wider text-slate-500">
            <Plug className="h-3.5 w-3.5" />
            Room Plugins
          </div>
          <div className="max-h-36 space-y-1.5 overflow-y-auto">
            {allPlugins.map((plugin) => {
              const isAssigned =
                activeRoomPluginIds.has(plugin.id) || activeRoomPluginIds.has(plugin.name)
              return (
                <label
                  key={plugin.id}
                  className="flex cursor-pointer items-center justify-between gap-2 rounded-lg px-2 py-1 text-xs hover:bg-slate-100"
                >
                  <div className="flex min-w-0 items-center gap-1.5">
                    <span className="truncate font-medium text-slate-800">{plugin.name}</span>
                    <span className="rounded bg-slate-200 px-1 py-0.5 text-[10px] font-medium text-slate-600">
                      {plugin.kind}
                    </span>
                  </div>
                  <input
                    type="checkbox"
                    aria-label={`Toggle room plugin ${plugin.name}`}
                    checked={isAssigned}
                    onChange={() => void onToggleRoomPlugin(activeRoom.id, plugin.id)}
                    className="h-3.5 w-3.5 rounded border-slate-300 text-indigo-600 focus:ring-indigo-500"
                  />
                </label>
              )
            })}
          </div>
        </div>
      )}
    </aside>
  )
}
