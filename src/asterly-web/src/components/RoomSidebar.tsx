import { Link } from 'react-router-dom'
import { useEffect, useRef, useState, type KeyboardEvent } from 'react'
import {
  Archive,
  ChevronDown,
  ChevronUp,
  Hash,
  MoreHorizontal,
  Pencil,
  Settings,
  Trash2,
  Users,
  Zap,
} from 'lucide-react'
import type { BotResponse, PendingApprovalResponse, RoomResponse } from '../types/api'
import { BotAvatar } from './BotAvatar'
import { useConfirm } from './ui/ConfirmDialog/useConfirm'

export interface RoomSidebarProps {
  rooms: RoomResponse[]
  activeRoomId: string | null
  allBots: BotResponse[]
  onSelectRoom: (roomId: string) => void
  onSelectBot: (botId: string) => void
  onEditRoom: (roomId: string) => void
  onArchiveRoom: (roomId: string, isArchived: boolean) => void
  onDeleteRoom: (roomId: string) => void
  pendingApprovals?: PendingApprovalResponse[]
  /** While rooms and bots load, or after a load failure, the lists must not claim to be empty. */
  runningRoomId?: string | null
  workspaceStatus?: 'loading' | 'ready' | 'error'
  onRetryWorkspace?: () => void
  /** The organization pins Turbo Mode off, so a stored room flag is not in effect and must not be shown as on. */
  turboManaged?: boolean
}

/** Lists longer than this get a filter field (issue 192). */
const FILTER_THRESHOLD = 8

/** Arrow keys, Home and End move focus between the items of a list (the elements marked data-nav-item). */
function handleListKeyDown(event: KeyboardEvent<HTMLElement>) {
  const keys = ['ArrowDown', 'ArrowUp', 'Home', 'End']
  if (!keys.includes(event.key)) return
  const items = Array.from(event.currentTarget.querySelectorAll<HTMLElement>('[data-nav-item]'))
  const index = items.findIndex((item) => item === document.activeElement)
  if (index < 0) return
  event.preventDefault()
  const target =
    event.key === 'Home' ? 0
    : event.key === 'End' ? items.length - 1
    : event.key === 'ArrowDown' ? Math.min(index + 1, items.length - 1)
    : Math.max(index - 1, 0)
  items[target]?.focus()
}

function ListFilter({ label, value, onChange }: { label: string; value: string; onChange: (value: string) => void }) {
  return (
    <input
      type="search"
      aria-label={label}
      placeholder={label}
      value={value}
      onChange={(event) => onChange(event.target.value)}
      className="mb-1 w-full rounded-md border border-slate-200 bg-white px-2 py-1 text-xs text-slate-700 placeholder:text-slate-500 focus-visible:outline-2 focus-visible:outline-indigo-600"
    />
  )
}

function WorkspaceStatusNote({ status, what, onRetry }: { status: 'loading' | 'error'; what: string; onRetry?: () => void }) {
  if (status === 'loading') {
    return <p role="status" className="px-2 py-1.5 text-xs text-slate-400">Loading {what}...</p>
  }
  return (
    <p className="px-2 py-1.5 text-xs text-slate-500">
      Could not load {what}.{' '}
      {onRetry && <button type="button" onClick={onRetry} className="font-medium text-indigo-700 underline">Retry</button>}
    </p>
  )
}

interface CollapsibleSectionProps {
  id: string
  label: string
  icon?: React.ReactNode
  count?: number | null
  children: React.ReactNode
  defaultOpen?: boolean
  className?: string
}

function CollapsibleSection({
  id,
  label,
  icon,
  count = null,
  children,
  defaultOpen = true,
  className = '',
}: CollapsibleSectionProps) {
  const [isOpen, setIsOpen] = useState(() => {
    try {
      const stored = localStorage.getItem(`sidebar-${id}`)
      if (stored !== null) return stored === 'true'
    } catch { /* localStorage unavailable */ }
    return defaultOpen
  })
  const toggleRef = useRef<HTMLButtonElement | null>(null)

  function handleToggle(open: boolean): void {
    setIsOpen(open)
    try { localStorage.setItem(`sidebar-${id}`, String(open)) } catch { /* ignore */ }
  }

  return (
    <section className={className}>
      <button
        ref={toggleRef}
        type="button"
        onClick={() => handleToggle(!isOpen)}
        aria-expanded={isOpen}
        className={`flex w-full items-center gap-1.5 rounded-md py-1.5 text-left text-caption font-semibold uppercase tracking-wider transition hover:text-slate-600 ${
          isOpen ? 'text-slate-500' : 'text-slate-400'
        }`}
      >
        {icon}
        <span>{label}</span>
        <span className="ml-auto flex shrink-0 items-center gap-1.5">
          {count !== null && (
            <span className="rounded-full border border-[var(--maf-line)] bg-slate-100 px-1.5 py-0.5 text-micro font-medium text-slate-700 dark:border-[var(--maf-line)] dark:bg-slate-800 dark:text-slate-200">
              {count}
            </span>
          )}
          <span aria-hidden="true">
            {isOpen ? <ChevronUp className="h-3.5 w-3.5" /> : <ChevronDown className="h-3.5 w-3.5" />}
          </span>
        </span>
      </button>
      {isOpen && <div className="mt-0.5">{children}</div>}
    </section>
  )
}

interface RoomNavigationItemProps {
  room: RoomResponse
  active: boolean
  canDelete: boolean
  isRunning?: boolean
  turboManaged?: boolean
  onSelect: (roomId: string) => void
  onEdit: (roomId: string) => void
  onArchive: (roomId: string, isArchived: boolean) => void
  onDelete: (roomId: string) => void
}

function RoomNavigationItem({
  room,
  active,
  canDelete,
  isRunning = false,
  turboManaged = false,
  onSelect,
  onEdit,
  onArchive,
  onDelete,
}: RoomNavigationItemProps) {
  const confirm = useConfirm()
  const [isMenuOpen, setIsMenuOpen] = useState(false)
  const menuButtonRef = useRef<HTMLButtonElement | null>(null)
  const containerRef = useRef<HTMLDivElement | null>(null)
  const isArchived = room.isArchived === true

  function closeMenu() {
    setIsMenuOpen(false)
  }

  // A menu that stays open after the user moves on (pointer elsewhere, Tab past the last action) is noise.
  useEffect(() => {
    if (!isMenuOpen) return
    const closeOnOutsidePress = (event: PointerEvent) => {
      if (!containerRef.current?.contains(event.target as Node)) setIsMenuOpen(false)
    }
    document.addEventListener('pointerdown', closeOnOutsidePress)
    return () => document.removeEventListener('pointerdown', closeOnOutsidePress)
  }, [isMenuOpen])

  return (
    <div
      ref={containerRef}
      className="relative"
      onBlur={(event) => {
        const next = event.relatedTarget as Node | null
        if (isMenuOpen && next && !event.currentTarget.contains(next)) setIsMenuOpen(false)
      }}
      onContextMenu={(event) => {
        event.preventDefault()
        setIsMenuOpen(true)
      }}
      onKeyDown={(event) => {
        if (event.key === 'Escape' && isMenuOpen) {
          event.preventDefault()
          event.stopPropagation()
          closeMenu()
          menuButtonRef.current?.focus()
        }
      }}
    >
      <div className="flex items-center gap-1">
        <button
          type="button"
          data-nav-item
          aria-current={active ? 'page' : undefined}
          onClick={() => { closeMenu(); onSelect(room.id) }}
          className={`flex min-w-0 flex-1 items-center justify-between gap-2 rounded-lg px-2.5 py-2 text-left text-sm transition ${
            active
              ? 'bg-indigo-50 font-medium text-indigo-700'
              : isArchived
                ? 'text-slate-500 hover:bg-slate-100'
                : 'text-slate-700 hover:bg-slate-100'
          }`}
        >
          <span data-room-name className="flex min-w-0 items-center gap-2">
            <Hash className="h-3.5 w-3.5 shrink-0 text-slate-400" />
            <span className="truncate">{room.name}</span>
            {room.turboModeEnabled && !turboManaged && (
              <>
                <Zap aria-hidden="true" className="h-3 w-3 shrink-0 text-amber-600" />
                <span className="sr-only">Turbo Mode is on</span>
              </>
            )}
          </span>
          {/* Bots in the room: a muted right-aligned column, not a pill, so it is not read as an unread-messages badge. */}
          <span
            title={`${room.bots.length} ${room.bots.length === 1 ? 'bot' : 'bots'}`}
            className="flex min-w-8 shrink-0 items-center justify-end gap-0.5 text-micro font-normal tabular-nums text-slate-500"
          >
            <Users aria-hidden="true" className="h-3 w-3" />
            {room.bots.length}
            <span className="sr-only"> {room.bots.length === 1 ? 'bot' : 'bots'}</span>
          </span>
        </button>
        <button
          ref={menuButtonRef}
          type="button"
          aria-label={`Room actions for ${room.name}`}
          aria-expanded={isMenuOpen}
          aria-controls={`room-actions-${room.id}`}
          onClick={() => setIsMenuOpen((open) => !open)}
          className="shrink-0 rounded-md p-1.5 text-slate-500 hover:bg-slate-200 hover:text-slate-800 focus-visible:outline focus-visible:outline-2 focus-visible:outline-indigo-600"
        >
          <MoreHorizontal className="h-4 w-4" aria-hidden="true" />
        </button>
      </div>
      {isMenuOpen && (
        <div
          id={`room-actions-${room.id}`}
          role="group"
          aria-label={`Room actions for ${room.name}`}
          className="absolute right-0 top-full z-20 mt-1 min-w-40 rounded-lg border border-slate-200 bg-white p-1 shadow-lg"
        >
          <button
            type="button"
            onClick={() => {
              closeMenu()
              onEdit(room.id)
            }}
            className="flex w-full items-center gap-2 rounded-md px-3 py-2 text-left text-sm text-slate-700 hover:bg-slate-100"
          >
            <Pencil className="h-4 w-4" aria-hidden="true" />
            Edit room
          </button>
          <button
            type="button"
            onClick={() => {
              closeMenu()
              onArchive(room.id, !isArchived)
            }}
            className="flex w-full items-center gap-2 rounded-md px-3 py-2 text-left text-sm text-slate-700 hover:bg-slate-100"
          >
            <Archive className="h-4 w-4" aria-hidden="true" />
            {isArchived ? 'Unarchive room' : 'Archive room'}
          </button>
          <button
            type="button"
            disabled={!canDelete}
            title={canDelete ? undefined : 'Keep at least one group room.'}
            onClick={async () => {
              closeMenu()
              if (!canDelete) return
              await confirm({
                title: `Delete the room ${room.name}?`,
                message: `The room and its message history are removed.${isRunning ? ' Its active run will be cancelled.' : ''}`,
                confirmLabel: 'Delete room',
                action: () => onDelete(room.id),
              })
            }}
            className="flex w-full items-center gap-2 rounded-md px-3 py-2 text-left text-sm text-red-700 hover:bg-red-50 disabled:cursor-not-allowed disabled:opacity-50"
          >
            <Trash2 className="h-4 w-4" aria-hidden="true" />
            Delete room
          </button>
        </div>
      )}
    </div>
  )
}

export function RoomSidebar({
  rooms,
  activeRoomId,
  allBots,
  onSelectRoom,
  onSelectBot,
  onEditRoom,
  onArchiveRoom,
  onDeleteRoom,
  pendingApprovals = [],
  workspaceStatus = 'ready',
  runningRoomId = null,
  onRetryWorkspace,
  turboManaged = false,
}: RoomSidebarProps) {
  const [isOpen, setIsOpen] = useState(false)
  const toggleRef = useRef<HTMLButtonElement | null>(null)
  const groupRooms = rooms.filter((r) => !r.isDirect)
  const activeRooms = groupRooms.filter((r) => !r.isArchived)
  const archivedRooms = groupRooms.filter((r) => r.isArchived)
  const activeRoom = rooms.find((r) => r.id === activeRoomId) ?? null
  const enabledBots = allBots.filter((b) => b.isEnabled)
  const [roomFilter, setRoomFilter] = useState('')
  const [botFilter, setBotFilter] = useState('')
  const matches = (name: string, filter: string) => name.toLowerCase().includes(filter.trim().toLowerCase())
  const shownRooms = activeRooms.filter((r) => matches(r.name, roomFilter))
  const shownBots = enabledBots.filter((b) => matches(b.name, botFilter))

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

      <div className="custom-scrollbar flex-1 space-y-5 overflow-y-auto p-3">
        {pendingApprovals.length > 0 && (
          <CollapsibleSection id="approvals" label="Pending approvals" count={pendingApprovals.length} defaultOpen={true}>
            <nav className="space-y-0.5" aria-label="Pending approvals">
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
          </CollapsibleSection>
        )}

        <CollapsibleSection id="rooms" label="Rooms" count={activeRooms.length}>
          {activeRooms.length > FILTER_THRESHOLD && <ListFilter label="Filter rooms" value={roomFilter} onChange={setRoomFilter} />}
          <nav className="space-y-0.5" aria-label="Chat rooms" onKeyDown={handleListKeyDown}>
            {workspaceStatus !== 'ready' && activeRooms.length === 0 ? (
              <WorkspaceStatusNote status={workspaceStatus} what="rooms" onRetry={onRetryWorkspace} />
            ) : activeRooms.length === 0 ? (
              <p className="px-2 py-1.5 text-xs text-slate-400">
                {archivedRooms.length > 0
                  ? 'No active rooms. Check Archived below or add a room in Settings.'
                  : 'No rooms configured.'}
              </p>
            ) : shownRooms.length === 0 ? (
              <p className="px-2 py-1.5 text-xs text-slate-500">No rooms match.</p>
            ) : (
              shownRooms.map((room) => (
                <RoomNavigationItem
                  key={room.id}
                  room={room}
                  isRunning={room.id === runningRoomId}
                  turboManaged={turboManaged}
                  active={room.id === activeRoomId}
                  canDelete={groupRooms.length > 1}
                  onSelect={(roomId) => { onSelectRoom(roomId); closeNavigation() }}
                  onEdit={(roomId) => { onEditRoom(roomId); closeNavigation() }}
                  onArchive={(roomId, archived) => { onArchiveRoom(roomId, archived); closeNavigation() }}
                  onDelete={(roomId) => { onDeleteRoom(roomId); closeNavigation() }}
                />
              ))
            )}
          </nav>
        </CollapsibleSection>

        {archivedRooms.length > 0 && (
          <CollapsibleSection id="archived" label="Archived" count={archivedRooms.length} defaultOpen={false}>
            <nav className="space-y-0.5" aria-label="Archived chat rooms" onKeyDown={handleListKeyDown}>
              {archivedRooms.map((room) => (
                <RoomNavigationItem
                  key={room.id}
                  room={room}
                  isRunning={room.id === runningRoomId}
                  turboManaged={turboManaged}
                  active={room.id === activeRoomId}
                  canDelete={groupRooms.length > 1}
                  onSelect={(roomId) => { onSelectRoom(roomId); closeNavigation() }}
                  onEdit={(roomId) => { onEditRoom(roomId); closeNavigation() }}
                  onArchive={(roomId, archived) => { onArchiveRoom(roomId, archived); closeNavigation() }}
                  onDelete={(roomId) => { onDeleteRoom(roomId); closeNavigation() }}
                />
              ))}
            </nav>
          </CollapsibleSection>
        )}

        <CollapsibleSection id="bots" label="Bots" count={enabledBots.length}>
          {enabledBots.length > FILTER_THRESHOLD && <ListFilter label="Filter bots" value={botFilter} onChange={setBotFilter} />}
          <nav className="space-y-0.5" aria-label="Direct bot chats" onKeyDown={handleListKeyDown}>
            {workspaceStatus !== 'ready' && enabledBots.length === 0 ? (
              <WorkspaceStatusNote status={workspaceStatus} what="bots" onRetry={onRetryWorkspace} />
            ) : enabledBots.length === 0 ? (
              <p className="px-2 py-1.5 text-xs text-slate-400">
                No enabled bots.
              </p>
            ) : shownBots.length === 0 ? (
              <p className="px-2 py-1.5 text-xs text-slate-500">No bots match.</p>
            ) : (
              shownBots.map((bot) => {
                const isActive = Boolean(activeRoom?.isDirect && activeRoom.directBotId === bot.id)
                return (
                  <button
                    key={bot.id}
                    type="button"
                    data-nav-item
                    title={bot.roleDescription || undefined}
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
                    </div>
                  </button>
                )
              })
            )}
          </nav>
        </CollapsibleSection>
      </div>

      <div className="border-t border-slate-200 p-3">
        <Link
          to="/settings"
          title="Manage rooms, bots, endpoints and plugins"
          className="flex w-full items-center justify-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-100"
        >
          <Settings className="h-3.5 w-3.5" aria-hidden="true" />
          Workspace settings
        </Link>
      </div>
    </aside>
    </>
  )
}
