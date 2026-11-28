import { Link } from 'react-router-dom'
import { Hash, Settings } from 'lucide-react'
import type { BotResponse, RoomResponse } from '../types/api'
import { BotAvatar } from './BotAvatar'

export interface RoomSidebarProps {
  rooms: RoomResponse[]
  activeRoomId: string | null
  allBots: BotResponse[]
  onSelectRoom: (roomId: string) => void
  onSelectBot: (botId: string) => void
}

export function RoomSidebar({
  rooms,
  activeRoomId,
  allBots,
  onSelectRoom,
  onSelectBot,
}: RoomSidebarProps) {
  const groupRooms = rooms.filter((r) => !r.isDirect)
  const activeRoom = rooms.find((r) => r.id === activeRoomId) ?? null
  const enabledBots = allBots.filter((b) => b.isEnabled)

  return (
    <aside className="flex w-72 shrink-0 flex-col border-r border-slate-200 bg-slate-50">
      <div className="border-b border-slate-200 px-4 py-3">
        <span className="text-xs font-semibold uppercase tracking-wider text-slate-500">
          Chats
        </span>
      </div>

      <div className="flex-1 space-y-5 overflow-y-auto p-3">
        <section>
          <div className="mb-1.5 px-2 text-[11px] font-semibold uppercase tracking-wider text-slate-400">
            Rooms
          </div>
          <nav className="space-y-0.5" aria-label="Chat rooms">
            {groupRooms.length === 0 ? (
              <p className="px-2 py-1.5 text-xs text-slate-400">
                No rooms configured.
              </p>
            ) : (
              groupRooms.map((room) => {
                const isActive = room.id === activeRoomId
                return (
                  <button
                    key={room.id}
                    type="button"
                    onClick={() => onSelectRoom(room.id)}
                    className={`flex w-full items-center justify-between gap-2 rounded-lg px-2.5 py-2 text-left text-sm transition ${
                      isActive
                        ? 'bg-indigo-50 font-medium text-indigo-700'
                        : 'text-slate-700 hover:bg-slate-100'
                    }`}
                  >
                    <span className="flex min-w-0 items-center gap-2">
                      <Hash className="h-3.5 w-3.5 shrink-0 text-slate-400" />
                      <span className="truncate">{room.name}</span>
                    </span>
                    <span className="shrink-0 rounded-full bg-slate-200/70 px-1.5 py-0.5 text-[10px] font-medium text-slate-600">
                      {room.bots.length}
                    </span>
                  </button>
                )
              })
            )}
          </nav>
        </section>

        <section>
          <div className="mb-1.5 px-2 text-[11px] font-semibold uppercase tracking-wider text-slate-400">
            Bots
          </div>
          <nav className="space-y-0.5" aria-label="Direct bot chats">
            {enabledBots.length === 0 ? (
              <p className="px-2 py-1.5 text-xs text-slate-400">
                No enabled bots.
              </p>
            ) : (
              enabledBots.map((bot) => {
                const isActive = Boolean(activeRoom?.isDirect && activeRoom.directBotId === bot.id)
                return (
                  <button
                    key={bot.id}
                    type="button"
                    onClick={() => onSelectBot(bot.id)}
                    className={`flex w-full items-center gap-2.5 rounded-lg px-2.5 py-2 text-left transition ${
                      isActive
                        ? 'bg-indigo-50 text-indigo-700'
                        : 'text-slate-700 hover:bg-slate-100'
                    }`}
                  >
                    <BotAvatar
                      name={bot.name}
                      avatarIcon={bot.avatarIcon}
                      avatarColor={bot.avatarColor}
                      size="sm"
                    />
                    <div className="min-w-0 flex-1">
                      <div className={`truncate text-sm ${isActive ? 'font-semibold' : 'font-medium'}`}>
                        {bot.name}
                      </div>
                      {bot.roleDescription && (
                        <div className="truncate text-[11px] text-slate-400">
                          {bot.roleDescription}
                        </div>
                      )}
                    </div>
                  </button>
                )
              })
            )}
          </nav>
        </section>
      </div>

      <div className="border-t border-slate-200 p-3">
        <Link
          to="/settings"
          className="flex w-full items-center justify-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-100"
        >
          <Settings className="h-3.5 w-3.5" />
          Manage Rooms &amp; Bots in Settings
        </Link>
      </div>
    </aside>
  )
}
