import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { RoomsSettingsTab } from './RoomsSettingsTab'
import { createRoom } from '../../api/client'
import type { RoomResponse } from '../../types/api'

vi.mock('../../api/client', () => ({
  createRoom: vi.fn(),
  deleteRoom: vi.fn(),
  updateRoom: vi.fn(),
  updateRoomBots: vi.fn(),
}))

afterEach(() => {
  vi.clearAllMocks()
})

function openNewRoomForm() {
  const onRoomsChange = vi.fn()
  render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={onRoomsChange} />)
  fireEvent.click(screen.getByRole('button', { name: /new room/i }))
  fireEvent.change(screen.getByLabelText(/room name/i), { target: { value: 'budgeted' } })
  return onRoomsChange
}

describe('RoomsSettingsTab run limits', () => {
  it('sends the per-room token budget', async () => {
    const created: RoomResponse = {
      id: 'room-1', name: 'budgeted', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], maxTokensPerRun: 4000,
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    const onRoomsChange = openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/max tokens per run/i), { target: { value: '4000' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(onRoomsChange).toHaveBeenCalledWith([created]))
    expect(createRoom).toHaveBeenCalledWith(expect.objectContaining({ maxTokensPerRun: 4000 }))
  })

  it('sends the room rules', async () => {
    const created: RoomResponse = {
      id: 'room-2', name: 'budgeted', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], rules: 'Answer in Italian.',
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    const onRoomsChange = openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/room rules/i), { target: { value: 'Answer in Italian.' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(onRoomsChange).toHaveBeenCalledWith([created]))
    expect(createRoom).toHaveBeenCalledWith(expect.objectContaining({ rules: 'Answer in Italian.' }))
  })

  it('shows the server message when a limit exceeds the global cap', async () => {
    vi.mocked(createRoom).mockRejectedValue(
      new Error('MaxTokensPerRun cannot exceed the global limit of 200000 tokens per run (Limits:MaxTokensPerRun).'),
    )
    openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/max tokens per run/i), { target: { value: '999999' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent('cannot exceed the global limit of 200000')
  })
})
