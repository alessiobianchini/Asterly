import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { RoomSidebar } from './RoomSidebar'
import { ConfirmProvider } from './ui/ConfirmDialog/ConfirmDialog'
import type { BotResponse, PendingApprovalResponse, RoomResponse } from '../types/api'

const rooms: RoomResponse[] = [
  { id: 'room-1', name: 'release', maxConsecutiveTurns: 6, pluginBindingsJson: '[]', createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false },
  { id: 'room-2', name: 'ops', maxConsecutiveTurns: 6, pluginBindingsJson: '[]', createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false },
]

const pending: PendingApprovalResponse[] = [
  {
    id: 'a1',
    chatRoomId: 'room-2',
    botDefinitionId: 'bot-1',
    botName: 'Deployer',
    title: 'Restart the service',
    rationale: 'r',
    impact: 'i',
    status: 'Pending',
    comment: null,
    createdAt: '2026-11-30T10:00:00Z',
    resolvedAt: null,
  },
]

function renderSidebar({
  onSelectRoom = vi.fn(),
  pendingApprovals = pending,
  roomList = rooms,
  onEditRoom = vi.fn(),
  onArchiveRoom = vi.fn(),
  onDeleteRoom = vi.fn(),
  allBots = [],
  workspaceStatus,
  onRetryWorkspace,
  runningRoomId,
  turboManaged,
}: {
  onSelectRoom?: (roomId: string) => void
  pendingApprovals?: PendingApprovalResponse[]
  roomList?: RoomResponse[]
  onEditRoom?: (roomId: string) => void
  onArchiveRoom?: (roomId: string, isArchived: boolean) => void
  onDeleteRoom?: (roomId: string) => void
  allBots?: BotResponse[]
  workspaceStatus?: 'loading' | 'ready' | 'error'
  onRetryWorkspace?: () => void
  runningRoomId?: string | null
  turboManaged?: boolean
} = {}) {
  render(
    <ConfirmProvider>
      <MemoryRouter>
        <RoomSidebar
          rooms={roomList}
          activeRoomId="room-1"
          allBots={allBots}
          onSelectRoom={onSelectRoom}
          onSelectBot={vi.fn()}
          pendingApprovals={pendingApprovals}
          onEditRoom={onEditRoom}
          onArchiveRoom={onArchiveRoom}
          onDeleteRoom={onDeleteRoom}
          workspaceStatus={workspaceStatus}
          onRetryWorkspace={onRetryWorkspace}
          runningRoomId={runningRoomId}
          turboManaged={turboManaged}
        />
      </MemoryRouter>
    </ConfirmProvider>,
  )
  return onSelectRoom
}

beforeEach(() => {
  vi.resetModules()
  localStorage.clear()
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('RoomSidebar bot count', () => {
  it('shows the number of bots next to the room name, as an explained attribute and not a notification pill', () => {
    renderSidebar({ roomList: [{ ...rooms[0], bots: [] }, rooms[1]] })

    const row = screen.getByRole('button', { name: /^release/ })
    const count = within(row).getByTitle(/^\d+ bots?$/)
    expect(count).toHaveTextContent(/^\d+ bots?$/)
    expect(count.className).not.toContain('rounded-full')
    // A right-aligned column of its own, after the name group and before the room actions button.
    expect(row.querySelector('[data-room-name]')?.contains(count)).toBe(false)
    expect(count.className).toContain('justify-end')
  })
})

describe('RoomSidebar Turbo Mode marker (issue 415)', () => {
  it('marks a room that has Turbo Mode on with a text alternative', () => {
    renderSidebar({ roomList: [{ ...rooms[0], turboModeEnabled: true }, rooms[1]] })

    expect(screen.getAllByText('Turbo Mode is on')).toHaveLength(1)
    expect(screen.getByRole('button', { name: /^release/ })).toHaveTextContent('Turbo Mode is on')
    expect(screen.getByRole('button', { name: /^ops/ })).not.toHaveTextContent('Turbo Mode is on')
  })

  it('does not claim Turbo Mode is on when the organization has disabled it', () => {
    renderSidebar({ roomList: [{ ...rooms[0], turboModeEnabled: true }, rooms[1]], turboManaged: true })

    expect(screen.queryByText('Turbo Mode is on')).not.toBeInTheDocument()
    // The row keeps its accessible name (WCAG 2.5.3): only the claim goes away.
    expect(screen.getByRole('button', { name: /^release/ })).toBeInTheDocument()
  })
})

describe('RoomSidebar pending approvals', () => {
  it('exposes a mobile disclosure and closes it after choosing a room', () => {
    const onSelectRoom = vi.fn()
    renderSidebar({ onSelectRoom })
    const toggle = screen.getByRole('button', { name: /chats/i })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(toggle)
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
    fireEvent.click(screen.getByRole('button', { name: /^release/i }))
    expect(onSelectRoom).toHaveBeenCalledWith('room-1')
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
  })

  it('closes the mobile navigation with Escape and returns focus to its toggle', () => {
    renderSidebar()
    const toggle = screen.getByRole('button', { name: /chats/i })
    fireEvent.click(toggle)
    const room = screen.getByRole('button', { name: /^release/i })
    room.focus()
    fireEvent.keyDown(room, { key: 'Escape' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(toggle).toHaveFocus()
  })

  it('lists pending approvals of every room and opens the room on click', () => {
    const onSelectRoom = vi.fn()
    renderSidebar({ onSelectRoom })

    // The "Pending approvals" section header is a button with count
    const sectionBtn = screen.getByRole('button', { name: /pending approvals.*1/i })
    expect(sectionBtn).toBeInTheDocument()
    expect(sectionBtn).toHaveAttribute('aria-expanded', 'true')

    // The list is a nav with aria-label
    const list = screen.getByRole('navigation', { name: /pending approvals/i })
    expect(list).toBeInTheDocument()
    
    // The approval item is a button
    const item = screen.getByRole('button', { name: /restart the service/i })
    expect(item).toHaveTextContent('Deployer')
    expect(item).toHaveTextContent('ops')

    fireEvent.click(item)
    expect(onSelectRoom).toHaveBeenCalledWith('room-2')
  })

  it('hides the section when nothing is pending', () => {
    renderSidebar({ pendingApprovals: [] })
    expect(screen.queryByRole('button', { name: /pending approvals/i })).not.toBeInTheDocument()
  })
})

describe('RoomSidebar room actions', () => {
  it('opens the room menu on right-click and exposes edit, archive, and delete actions', async () => {
    const onEditRoom = vi.fn()
    const onArchiveRoom = vi.fn()
    const onDeleteRoom = vi.fn()
    renderSidebar({ onEditRoom, onArchiveRoom, onDeleteRoom })

    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })

    const menu = screen.getByRole('group', { name: 'Room actions for release' })
    expect(menu).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit room' }))
    expect(onEditRoom).toHaveBeenCalledWith('room-1')

    fireEvent.contextMenu(screen.getByRole('button', { name: /^ops/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Archive room' }))
    expect(onArchiveRoom).toHaveBeenCalledWith('room-2', true)

    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Delete room' }))

    const dialog = await screen.findByRole('alertdialog')
    expect(within(dialog).getByText('Delete the room release?')).toBeInTheDocument()
    expect(within(dialog).getByText(/message history are removed/)).toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))
    await waitFor(() => expect(onDeleteRoom).toHaveBeenCalledWith('room-1'))
  })

  it('offers unarchive from the archived room list and supports the overflow button', () => {
    const onArchiveRoom = vi.fn()
    const archivedRooms = rooms.map((room) =>
      room.id === 'room-1' ? { ...room, isArchived: true } : room,
    )
    renderSidebar({ roomList: archivedRooms, onArchiveRoom })

    // The "Archived" section header is a button (starts closed by default)
    const archivedSectionBtn = screen.getByRole('button', { name: /archived.*1/i })
    expect(archivedSectionBtn).toHaveAttribute('aria-expanded', 'false')

    // Expand the archived section
    fireEvent.click(archivedSectionBtn)
    expect(archivedSectionBtn).toHaveAttribute('aria-expanded', 'true')

    // Now click the room action button (now visible since section is open)
    fireEvent.click(screen.getByRole('button', { name: 'Room actions for release' }))
    fireEvent.click(screen.getByRole('button', { name: 'Unarchive room' }))

    expect(onArchiveRoom).toHaveBeenCalledWith('room-1', false)
  })

  it('supports keyboard dismissal and returns focus to the room action button', () => {
    renderSidebar()
    const trigger = screen.getByRole('button', { name: 'Room actions for release' })
    fireEvent.click(trigger)
    const editAction = screen.getByRole('button', { name: 'Edit room' })
    editAction.focus()
    fireEvent.keyDown(editAction, { key: 'Escape' })

    expect(screen.queryByRole('group', { name: 'Room actions for release' })).not.toBeInTheDocument()
    expect(trigger).toHaveFocus()
  })

  it('closes the room actions when focus tabs out of the menu or the user clicks elsewhere', () => {
    renderSidebar()
    const open = () => fireEvent.click(screen.getByRole('button', { name: 'Room actions for release' }))
    const menu = () => screen.queryByRole('group', { name: 'Room actions for release' })

    // Focus moving inside the menu keeps it open.
    open()
    const edit = screen.getByRole('button', { name: 'Edit room' })
    edit.focus()
    fireEvent.blur(edit, { relatedTarget: screen.getByRole('button', { name: 'Archive room' }) })
    expect(menu()).toBeInTheDocument()

    // Focus leaving the room item closes it.
    const del = screen.getByRole('button', { name: 'Delete room' })
    del.focus()
    fireEvent.blur(del, { relatedTarget: screen.getByRole('button', { name: 'Room actions for ops' }) })
    expect(menu()).not.toBeInTheDocument()

    // A pointer press outside closes it as well.
    open()
    expect(menu()).toBeInTheDocument()
    fireEvent.pointerDown(document.body)
    expect(menu()).not.toBeInTheDocument()
  })

  it('does not delete a room when confirmation is declined', async () => {
    const onDeleteRoom = vi.fn()
    renderSidebar({ onDeleteRoom })

    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Delete room' }))

    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(onDeleteRoom).not.toHaveBeenCalled()
  })

  it('shows active and archived rooms in separate collapsible sections', () => {
    const archivedRooms = rooms.map((room) =>
      room.id === 'room-1' ? { ...room, isArchived: true } : room,
    )
    renderSidebar({ roomList: archivedRooms })

    // "Rooms" section header (active rooms)
    const roomsSectionBtn = screen.getByRole('button', { name: /rooms.*1/i })
    expect(roomsSectionBtn).toBeInTheDocument()
    expect(roomsSectionBtn).toHaveAttribute('aria-expanded', 'true')

    // "Archived" section header (starts closed)
    const archivedSectionBtn = screen.getByRole('button', { name: /archived.*1/i })
    expect(archivedSectionBtn).toBeInTheDocument()
    expect(archivedSectionBtn).toHaveAttribute('aria-expanded', 'false')

    // Release is archived, so it should be under archived (after expanding)
    fireEvent.click(archivedSectionBtn)
    expect(screen.getByRole('button', { name: /^release/i })).toBeInTheDocument()

    // Ops is active
    expect(screen.getByRole('button', { name: /^ops/i })).toBeInTheDocument()
  })

  it('shows pending approval count badge on room section', () => {
    const onSelectRoom = vi.fn()
    renderSidebar({ onSelectRoom, pendingApprovals: pending })

    // The "Rooms" section header shows the count of active rooms (2 in default setup)
    const roomsSectionBtn = screen.getByRole('button', { name: /rooms.*2/i })
    expect(roomsSectionBtn).toBeInTheDocument()

    // The "Pending approvals" section header shows count of 1
    const approvalsSectionBtn = screen.getByRole('button', { name: /pending approvals.*1/i })
    expect(approvalsSectionBtn).toBeInTheDocument()
  })

  it('keeps a section count next to its collapse chevron, not floating in the middle of the header', () => {
    renderSidebar({})

    const header = screen.getByRole('button', { name: /^rooms.*2/i })
    const count = within(header).getByText('2')
    const chevron = header.querySelector('svg')!.parentElement!

    // One right-aligned group holds both, so the free space sits between the label and the count.
    expect(count.parentElement).toBe(chevron.parentElement)
    expect(count.parentElement!.className).toContain('ml-auto')
    expect(count.className).not.toContain('ml-auto')
  })

  it('toggles sections open and closed with aria-expanded', () => {
    const archivedRooms = rooms.map((room) =>
      room.id === 'room-1' ? { ...room, isArchived: true } : room,
    )
    renderSidebar({ roomList: archivedRooms })

    // Archived section starts closed by default
    const archivedBtn = screen.getByRole('button', { name: /archived.*1/i })
    expect(archivedBtn).toHaveAttribute('aria-expanded', 'false')

    // Expand it
    fireEvent.click(archivedBtn)
    expect(archivedBtn).toHaveAttribute('aria-expanded', 'true')

    // Collapse it again
    fireEvent.click(archivedBtn)
    expect(archivedBtn).toHaveAttribute('aria-expanded', 'false')
  })

  it('renders Bots section with enabled bots count', () => {
    const bots = [
      { 
        id: 'bot-1', 
        name: 'TestBot', 
        avatarIcon: 'Bot', 
        avatarColor: 'blue', 
        roleDescription: 'A test bot', 
        isEnabled: true, 
        systemPrompt: '', 
        llmEndpointId: null,
        baseUrlOverride: null,
        hasApiKeyOverride: false,
        modelIdOverride: null,
        approvalPolicy: 'None' as const,
        pluginBindingsJson: '[]',
        mcpServerIdsJson: '[]',
        createdAt: '2026-11-30T10:00:00Z',
      },
    ]
    renderSidebar({ allBots: bots })

    const botsSectionBtn = screen.getByRole('button', { name: /bots.*1/i })
    expect(botsSectionBtn).toBeInTheDocument()
    expect(botsSectionBtn).toHaveAttribute('aria-expanded', 'true')

    // Bot item should be visible
    expect(screen.getByRole('button', { name: /testbot/i })).toBeInTheDocument()
  })

  it('shows zero count for Bots section when no enabled bots', () => {
    renderSidebar({ allBots: [] })

    const botsSectionBtn = screen.getByRole('button', { name: /bots.*0/i })
    expect(botsSectionBtn).toBeInTheDocument()
  })
})
describe('RoomSidebar before the workspace is loaded', () => {
  it('says Loading instead of claiming there are no rooms or bots', () => {
    renderSidebar({ roomList: [], pendingApprovals: [], workspaceStatus: 'loading' })
    expect(screen.getByText('Loading rooms...')).toBeInTheDocument()
    expect(screen.getByText('Loading bots...')).toBeInTheDocument()
    expect(screen.queryByText('No rooms configured.')).not.toBeInTheDocument()
    expect(screen.queryByText('No enabled bots.')).not.toBeInTheDocument()
  })

  it('offers Retry after a load failure instead of the empty message', () => {
    const onRetry = vi.fn()
    renderSidebar({ roomList: [], pendingApprovals: [], workspaceStatus: 'error', onRetryWorkspace: onRetry })
    expect(screen.queryByText('No rooms configured.')).not.toBeInTheDocument()
    fireEvent.click(screen.getAllByRole('button', { name: 'Retry' })[0])
    expect(onRetry).toHaveBeenCalled()
  })
})

describe('RoomSidebar delete confirmation during a run', () => {
  it('warns that deleting the room cancels its active run', async () => {
    renderSidebar({ runningRoomId: 'room-1' })

    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Delete room' }))

    const dialog = await screen.findByRole('alertdialog')
    expect(within(dialog).getByText(/active run will be cancelled/)).toBeInTheDocument()
  })

  it('keeps the plain message for a room that is not running', async () => {
    renderSidebar({ runningRoomId: 'room-2' })

    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Delete room' }))

    const dialog = await screen.findByRole('alertdialog')
    expect(within(dialog).getByText('The room and its message history are removed.')).toBeInTheDocument()
  })
})

function makeBots(count: number): BotResponse[] {
  return Array.from({ length: count }, (_, index) => ({
    id: `bot-${index + 1}`,
    name: `Bot${index + 1}`,
    avatarIcon: 'Bot',
    avatarColor: 'blue',
    roleDescription: `Does job number ${index + 1}`,
    isEnabled: true,
    systemPrompt: '',
    llmEndpointId: null,
    baseUrlOverride: null,
    hasApiKeyOverride: false,
    modelIdOverride: null,
    approvalPolicy: 'None' as const,
    pluginBindingsJson: '[]',
    mcpServerIdsJson: '[]',
    createdAt: '2026-11-30T10:00:00Z',
  }))
}

function makeRooms(count: number): RoomResponse[] {
  return Array.from({ length: count }, (_, index) => ({
    id: `r-${index + 1}`,
    name: `room-${index + 1}`,
    maxConsecutiveTurns: 6,
    pluginBindingsJson: '[]',
    createdAt: '2026-11-30T10:00:00Z',
    bots: [],
    turboModeEnabled: false,
  }))
}

describe('RoomSidebar navigation (issue 192)', () => {
  it('shows only the name in a bot row and keeps the role as tooltip and accessible description', () => {
    renderSidebar({ allBots: makeBots(2) })

    const row = screen.getByRole('button', { name: 'Bot1' })
    expect(screen.queryByText('Does job number 1')).not.toBeInTheDocument()
    expect(row).toHaveAttribute('title', 'Does job number 1')
    expect(row).toHaveAccessibleDescription('Does job number 1')
  })

  it('offers a filter only when a list is long, and narrows the list as the user types', () => {
    const { unmount } = render(
      <MemoryRouter>
        <RoomSidebar rooms={rooms} activeRoomId="room-1" allBots={makeBots(3)} onSelectRoom={vi.fn()} onSelectBot={vi.fn()} onEditRoom={vi.fn()} onArchiveRoom={vi.fn()} onDeleteRoom={vi.fn()} />
      </MemoryRouter>,
    )
    expect(screen.queryByRole('searchbox', { name: 'Filter bots' })).not.toBeInTheDocument()
    unmount()

    renderSidebar({ allBots: makeBots(10) })
    const filter = screen.getByRole('searchbox', { name: 'Filter bots' })
    fireEvent.change(filter, { target: { value: 'bot10' } })

    expect(screen.getByRole('button', { name: 'Bot10' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Bot2' })).not.toBeInTheDocument()
    fireEvent.change(filter, { target: { value: 'zzz' } })
    expect(screen.getByText('No bots match.')).toBeInTheDocument()
  })

  it('filters long room lists too', () => {
    renderSidebar({ roomList: makeRooms(9), pendingApprovals: [] })

    fireEvent.change(screen.getByRole('searchbox', { name: 'Filter rooms' }), { target: { value: 'room-9' } })

    expect(screen.getByRole('button', { name: /^room-9/ })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^room-2/ })).not.toBeInTheDocument()
  })

  it('moves between bots with the arrow keys, Home and End', () => {
    renderSidebar({ allBots: makeBots(4) })
    const first = screen.getByRole('button', { name: 'Bot1' })
    first.focus()

    fireEvent.keyDown(first, { key: 'ArrowDown' })
    expect(screen.getByRole('button', { name: 'Bot2' })).toHaveFocus()

    fireEvent.keyDown(document.activeElement as Element, { key: 'End' })
    expect(screen.getByRole('button', { name: 'Bot4' })).toHaveFocus()

    fireEvent.keyDown(document.activeElement as Element, { key: 'ArrowDown' })
    expect(screen.getByRole('button', { name: 'Bot4' })).toHaveFocus()

    fireEvent.keyDown(document.activeElement as Element, { key: 'ArrowUp' })
    expect(screen.getByRole('button', { name: 'Bot3' })).toHaveFocus()

    fireEvent.keyDown(document.activeElement as Element, { key: 'Home' })
    expect(screen.getByRole('button', { name: 'Bot1' })).toHaveFocus()
  })

  it('moves between rooms with the arrow keys without stopping on the room action buttons', () => {
    renderSidebar({ roomList: makeRooms(3), pendingApprovals: [] })
    const first = screen.getByRole('button', { name: /^room-1/ })
    first.focus()

    fireEvent.keyDown(first, { key: 'ArrowDown' })

    expect(screen.getByRole('button', { name: /^room-2/ })).toHaveFocus()
  })

  it('names the persistent footer link Workspace settings', () => {
    renderSidebar()

    expect(screen.getByRole('link', { name: /^Workspace settings/ })).toHaveAttribute('href', '/settings')
  })
})
