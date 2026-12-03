import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { RoomSidebar } from './RoomSidebar'
import type { PendingApprovalResponse, RoomResponse } from '../types/api'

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
}: {
  onSelectRoom?: (roomId: string) => void
  pendingApprovals?: PendingApprovalResponse[]
  roomList?: RoomResponse[]
  onEditRoom?: (roomId: string) => void
  onArchiveRoom?: (roomId: string, isArchived: boolean) => void
  onDeleteRoom?: (roomId: string) => void
} = {}) {
  render(
    <MemoryRouter>
      <RoomSidebar
        rooms={roomList}
        activeRoomId="room-1"
        allBots={[]}
        onSelectRoom={onSelectRoom}
        onSelectBot={vi.fn()}
        pendingApprovals={pendingApprovals}
        onEditRoom={onEditRoom}
        onArchiveRoom={onArchiveRoom}
        onDeleteRoom={onDeleteRoom}
      />
    </MemoryRouter>,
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

    // The count is shown in the collapsible section header button
    const header = screen.getByRole('button', { name: /pending approvals.*1/i })
    expect(header).toBeInTheDocument()
    const list = screen.getByRole('navigation', { name: /pending approvals/i })
    expect(list).toBeInTheDocument()
    const item = screen.getByRole('button', { name: /restart the service/i })
    expect(item).toHaveTextContent('Deployer')
    expect(item).toHaveTextContent('ops')

    fireEvent.click(item)
    expect(onSelectRoom).toHaveBeenCalledWith('room-2')
  })

  it('hides the section when nothing is pending', () => {
    renderSidebar({ pendingApprovals: [] })
    expect(screen.queryByRole('navigation', { name: /pending approvals/i })).not.toBeInTheDocument()
  })
})

describe('RoomSidebar room actions', () => {
  it('opens the room menu on right-click and exposes edit, archive, and delete actions', () => {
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

    vi.spyOn(window, 'confirm').mockReturnValue(true)
    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Delete room' }))
    expect(window.confirm).toHaveBeenCalledWith('Delete room "release" and its message history?')
    expect(onDeleteRoom).toHaveBeenCalledWith('room-1')
  })

  it('offers unarchive from the archived room list and supports the overflow button', () => {
    const onArchiveRoom = vi.fn()
    const archivedRooms = rooms.map((room) =>
      room.id === 'room-1' ? { ...room, isArchived: true } : room,
    )
    renderSidebar({ roomList: archivedRooms, onArchiveRoom })

    // Expand the archived section first (defaults to closed)
    fireEvent.click(screen.getByRole('button', { name: /archived/i }))
    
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

  it('does not delete a room when confirmation is declined', () => {
    const onDeleteRoom = vi.fn()
    vi.spyOn(window, 'confirm').mockReturnValue(false)
    renderSidebar({ onDeleteRoom })

    fireEvent.contextMenu(screen.getByRole('button', { name: /^release/i }), { button: 2 })
    fireEvent.click(screen.getByRole('button', { name: 'Delete room' }))

    expect(onDeleteRoom).not.toHaveBeenCalled()
  })

  it('toggles sections open and closed with aria-expanded', () => {
    const archivedRooms = rooms.map((room) =>
      room.id === 'room-1' ? { ...room, isArchived: true } : room,
    )
    renderSidebar({ roomList: archivedRooms })
    
    // Archived section starts closed by default
    const archivedBtn = screen.getByRole('button', { name: /archived/i })
    expect(archivedBtn).toHaveAttribute('aria-expanded', 'false')
    
    // Expand it
    fireEvent.click(archivedBtn)
    expect(archivedBtn).toHaveAttribute('aria-expanded', 'true')
    
    // Collapse it again
    fireEvent.click(archivedBtn)
    expect(archivedBtn).toHaveAttribute('aria-expanded', 'false')
  })
})
