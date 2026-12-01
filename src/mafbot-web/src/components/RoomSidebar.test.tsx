import { describe, expect, it, vi } from 'vitest'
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

function renderSidebar(onSelectRoom = vi.fn(), pendingApprovals: PendingApprovalResponse[] = pending) {
  render(
    <MemoryRouter>
      <RoomSidebar
        rooms={rooms}
        activeRoomId="room-1"
        allBots={[]}
        onSelectRoom={onSelectRoom}
        onSelectBot={vi.fn()}
        pendingApprovals={pendingApprovals}
      />
    </MemoryRouter>,
  )
  return onSelectRoom
}

describe('RoomSidebar pending approvals', () => {
  it('exposes a mobile disclosure and closes it after choosing a room', () => {
    const onSelectRoom = renderSidebar()
    const toggle = screen.getByRole('button', { name: /chats/i })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(toggle)
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
    fireEvent.click(screen.getByRole('button', { name: /release/i }))
    expect(onSelectRoom).toHaveBeenCalledWith('room-1')
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
  })

  it('closes the mobile navigation with Escape and returns focus to its toggle', () => {
    renderSidebar()
    const toggle = screen.getByRole('button', { name: /chats/i })
    fireEvent.click(toggle)
    const room = screen.getByRole('button', { name: /release/i })
    room.focus()
    fireEvent.keyDown(room, { key: 'Escape' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(toggle).toHaveFocus()
  })

  it('lists pending approvals of every room and opens the room on click', () => {
    const onSelectRoom = renderSidebar()

    const list = screen.getByRole('navigation', { name: /pending approvals/i })
    expect(list).toHaveTextContent('Pending approvals (1)')
    const item = screen.getByRole('button', { name: /restart the service/i })
    expect(item).toHaveTextContent('Deployer')
    expect(item).toHaveTextContent('ops')

    fireEvent.click(item)
    expect(onSelectRoom).toHaveBeenCalledWith('room-2')
  })

  it('hides the section when nothing is pending', () => {
    renderSidebar(vi.fn(), [])
    expect(screen.queryByRole('navigation', { name: /pending approvals/i })).not.toBeInTheDocument()
  })
})
