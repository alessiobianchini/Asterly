import { Link } from 'react-router-dom'
import { useRef, useState } from 'react'
import { Hash, Settings, ShieldAlert } from 'lucide-react'
import type { BotResponse, PendingApprovalResponse, RoomResponse } from '../types/api'
import { BotAvatar } from './BotAvatar'

export interface RoomSidebarProps {
  rooms: RoomResponse[]
  activeRoomId: string | null
  allBots: BotResponse[]
  onSelectRoom: (roomId: string) => void
  onSelectBot: (botId: string) => void
  pendingApprovals?: PendingApprovalResponse[]
}

export function RoomSidebar({
  rooms,
  activeRoomId,
  allBots,
  onSelectRoom,
  onSelectBot,
  pendingApprovals = [],
}: RoomSidebarProps) {
  const [isOpen, setIsOpen] = useState(false)
  const toggleRef = useRef<HTMLButtonElement | null>(null)
  const groupRooms = rooms.filter((r) => !r.isDirect)
  const activeRoom = rooms.find((r) => r.id === activeRoomId) ?? null
  const enabledBots = allBots.filter((b) => b.isEnabled)

  function closeNavigation() {
    setIsOpen(false)
    if (isOpen) toggleRef.current?.focus()
  }

  return (
    <>
    <button ref={toggleRef} type="button" aria-expanded={isOpen} aria-controls="chat-navigation" onClick={() => setIsOpen((open) => !open)} className="shrink-0 border-b border-slate-200 bg-slate-50 px-4 py-2 text-left text-sm font-semibold text-slate-700 sm:hidden">
      {isOpen ? 'Hide chats' : 'Show chats'}
    </button>
    <aside id="chat-navigation" aria-label="Chats" onKeyDown={(event) => {
      if (event.key === 'Escape' && isOpen) {
        event.preventDefault()
        closeNavigation()
      }
    }} className={`${isOpen ? 'flex' : 'hidden'} max-h-60 w-full shrink-0 flex-col border-r border-slate-200 bg-slate-50 sm:flex sm:max-h-none sm:w-56 lg:w-72`}>
      <div className="flex items-center gap-2.5 border-b border-slate-200 px-4 py-3">
        <img src="/brand-mark.svg" alt="" className="h-8 w-8 shrink-0" />
        <div className="min-w-0">
          <div className="text-base font-semibold leading-tight text-slate-900">Asterly</div>
          <div className="truncate text-micro font-medium uppercase tracking-wider text-slate-500">
            Multi-agent workspace
          </div>
        </div>
      </div>

      <div className="flex-1 space-y-5 overflow-y-auto p-3">
        <div className="px-2 text-caption font-semibold uppercase tracking-wider text-slate-400">
          Chats
        </div>
        {pendingApprovals.length > 0 && (
          <section>
            <nav className="space-y-0.5" aria-label="Pending approvals">
              <div className="mb-1.5 flex items-center gap-1.5 px-2 text-caption font-semibold uppercase tracking-wider text-slate-400">
                <ShieldAlert className="h-3.5 w-3.5 text-amber-500" aria-hidden="true" />
                Pending approvals ({pendingApprovals.length})
              </div>
              {pendingApprovals.map((approval) => (
                <button
                  key={approval.id}
                  type="button"
                  onClick={() => { onSelectRoom(approval.chatRoomId); closeNavigation() }}
                  className="flex w-full flex-col rounded-lg px-2.5 py-1.5 text-left text-xs text-slate-700 hover:bg-slate-100"
                >
                  <span className="truncate font-medium">{approval.title}</span>
                  <span className="truncate text-slate-500">
                    {approval.botName} · {rooms.find((r) => r.id === approval.chatRoomId)?.name ?? 'Unknown room'}
                  </span>
                </button>
              ))}
            </nav>
          </section>
        )}

        <section>
          <div className="mb-1.5 px-2 text-caption font-semibold uppercase tracking-wider text-slate-400">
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
                    aria-current={isActive ? 'page' : undefined}
                    onClick={() => { onSelectRoom(room.id); closeNavigation() }}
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
                    <span className="shrink-0 rounded-full bg-slate-200/70 px-1.5 py-0.5 text-micro font-medium text-slate-600">
                      {room.bots.length}
                    </span>
                  </button>
                )
              })
            )}
          </nav>
        </section>

        <section>
          <div className="mb-1.5 px-2 text-caption font-semibold uppercase tracking-wider text-slate-400">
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
                    aria-current={isActive ? 'page' : undefined}
                    onClick={() => { onSelectBot(bot.id); closeNavigation() }}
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
                        <div className="truncate text-caption text-slate-400">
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
    </>
  )
}
