import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { RoomsSettingsTab } from './RoomsSettingsTab'
import { ApiError, archiveRoom, createRoom, deleteRoom, fetchBackupCopies, getRoomAutomation, updateRoom, updateRoomAutomation, updateRoomBots } from '../../api/client'
import { ConfirmProvider } from '../ui/ConfirmDialog/ConfirmDialog'
import type { BotResponse, RoomAutomationState, RoomResponse } from '../../types/api'

// The component branches on `instanceof ApiError`, so the mocked module has to export the real class.
vi.mock('../../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/client')>()),
  createRoom: vi.fn(),
  archiveRoom: vi.fn(),
  deleteRoom: vi.fn(),
  fetchBackupCopies: vi.fn(),
  getRoomIndexStatus: vi.fn(),
  getRoomAutomation: vi.fn(),
  updateRoom: vi.fn(),
  updateRoomAutomation: vi.fn(),
  updateRoomBots: vi.fn(),
}))

const automationDefaults: RoomAutomationState = {
  heartbeatEnabled: true,
  heartbeatMinutes: 15,
  watchdogEnabled: false,
  stallMinutes: 10,
  etag: 'v1',
}

const groupRoom: RoomResponse = {
  id: 'existing',
  name: 'release',
  maxConsecutiveTurns: 8,
  createdAt: '2026-11-30T10:00:00Z',
  bots: [],
  turboModeEnabled: false,
}

function automationState() {
  return {
    heartbeat: screen.getByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i }),
    heartbeatMinutes: screen.getByLabelText(/heartbeat interval in minutes/i),
    watchdog: screen.getByRole('checkbox', { name: /stall watchdog/i }),
  }
}

afterEach(() => {
  vi.clearAllMocks()
})

// Opening an editor now fetches the room's automation, so every test needs a resolving stub.
// The #598 erasure opt-in asks for the surviving copies first; defaulting to "none exist" keeps
// unrelated delete tests from seeing a second dialog.
beforeEach(() => {
  vi.mocked(getRoomAutomation).mockResolvedValue(automationDefaults)
  vi.mocked(fetchBackupCopies).mockResolvedValue({ count: 0, newestUtc: null, names: [] })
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
      id: 'room-1', name: 'budgeted', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], maxTokensPerRun: 4000, turboModeEnabled: false,
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    const onRoomsChange = openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/max tokens per run/i), { target: { value: '4000' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(onRoomsChange).toHaveBeenCalledWith([created]))
    expect(createRoom).toHaveBeenCalledWith(expect.objectContaining({ maxTokensPerRun: 4000 }))
  })

  it('inherits by default (sends -1) and sends 0 for unlimited', async () => {
    const created = { id: 'room-9', name: 'budgeted', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false } as RoomResponse
    vi.mocked(createRoom).mockResolvedValue(created)
    openNewRoomForm()
    const field = screen.getByLabelText(/max tokens per run/i)
    expect(field).toHaveAccessibleDescription(/0 = unlimited, empty = use the endpoint or global default/i)

    fireEvent.click(screen.getByRole('button', { name: /create room/i }))
    await waitFor(() => expect(createRoom).toHaveBeenCalledWith(expect.objectContaining({ maxTokensPerRun: -1 })))

    fireEvent.click(screen.getByRole('button', { name: /new room/i }))
    fireEvent.change(screen.getByLabelText(/room name/i), { target: { value: 'unlimited' } })
    fireEvent.change(screen.getByLabelText(/max tokens per run/i), { target: { value: '0' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))
    await waitFor(() => expect(createRoom).toHaveBeenLastCalledWith(expect.objectContaining({ maxTokensPerRun: 0 })))
  })

  it('sends the room rules', async () => {
    const created: RoomResponse = {
      id: 'room-2', name: 'budgeted', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], rules: 'Answer in Italian.', turboModeEnabled: false,
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    const onRoomsChange = openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/room rules/i), { target: { value: 'Answer in Italian.' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(onRoomsChange).toHaveBeenCalledWith([created]))
    expect(createRoom).toHaveBeenCalledWith(expect.objectContaining({ rules: 'Answer in Italian.' }))
  })

  it('keeps rules over the limit whole and does not save them', () => {
    openNewRoomForm()
    const rules = screen.getByLabelText<HTMLTextAreaElement>(/room rules/i)

    fireEvent.change(rules, { target: { value: 'a'.repeat(6000) } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    expect(rules.value).toHaveLength(6000)
    expect(screen.getByText('6000 of 4000 characters')).toBeTruthy()
    expect(createRoom).not.toHaveBeenCalled()
  })

  it('sends room-scoped project context', async () => {
    const created: RoomResponse = {
      id: 'room-3', name: 'budgeted', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], projectContext: 'Stack: .NET 11.', turboModeEnabled: false,
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    const onRoomsChange = openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/project context/i), { target: { value: '  Stack: .NET 11.  ' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(onRoomsChange).toHaveBeenCalledWith([created]))
    expect(createRoom).toHaveBeenCalledWith(expect.objectContaining({ projectContext: 'Stack: .NET 11.' }))
  })

  it('shows the server message when a limit exceeds the global cap', async () => {
    // The API builds this text from Limits:MaxTokensPerRun (RoomsEndpoints.cs), so the mock
    // must reuse the same number instead of hard-coding it twice.
    const globalLimit = 5000000
    vi.mocked(createRoom).mockRejectedValue(
      new Error(`MaxTokensPerRun cannot exceed the global limit of ${globalLimit} tokens per run (Limits:MaxTokensPerRun).`),
    )
    openNewRoomForm()

    fireEvent.change(screen.getByLabelText(/max tokens per run/i), { target: { value: '99999999' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(`cannot exceed the global limit of ${globalLimit}`)
  })
})

describe('RoomsSettingsTab room management', () => {
  it('blocks duplicate room names and explains how to resolve them', async () => {
    render(
      <RoomsSettingsTab
        rooms={[
          { id: 'existing', name: 'release', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false },
        ]}
        bots={[]}
        plugins={[]}
        onRoomsChange={vi.fn()}
      />,
    )
    fireEvent.click(screen.getByRole('button', { name: /new room/i }))
    fireEvent.change(screen.getByLabelText(/room name/i), { target: { value: ' RELEASE ' } })
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'A room named "release" already exists. Edit that room or choose a unique name.',
    )
    expect(createRoom).not.toHaveBeenCalled()
  })

  it('shows room state, archive controls, and visible edit actions', () => {
    render(
      <RoomsSettingsTab
        rooms={[
          { id: 'active', name: 'release', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false },
          { id: 'archived', name: 'old-release', maxConsecutiveTurns: 6, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false, isArchived: true },
        ]}
        bots={[]}
        plugins={[]}
        onRoomsChange={vi.fn()}
      />,
    )

    expect(screen.getByText('Active')).toBeInTheDocument()
    expect(screen.getByText('Archived')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Edit release' })).toHaveTextContent('Edit')
    expect(screen.getByRole('button', { name: 'Archive release' })).toHaveTextContent('Archive')
    expect(screen.getByRole('button', { name: 'Unarchive old-release' })).toHaveTextContent('Unarchive')
  })

  it('opens the requested room prefilled for editing', () => {
    render(
      <RoomsSettingsTab
        rooms={[
          { id: 'existing', name: 'release', maxConsecutiveTurns: 8, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false },
        ]}
        bots={[]}
        plugins={[]}
        onRoomsChange={vi.fn()}
        initialEditRoomId="existing"
      />,
    )

    expect(screen.getByRole('heading', { name: 'Edit release' })).toBeInTheDocument()
    expect(screen.getByLabelText(/room name/i)).toHaveValue('release')
    expect(screen.getByRole('button', { name: /save room/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /cancel/i })).toBeInTheDocument()
  })

  it('persists an archive toggle and updates the room list', async () => {
    const room: RoomResponse = {
      id: 'existing', name: 'release', maxConsecutiveTurns: 8, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false,
    }
    const archived = { ...room, isArchived: true }
    const onRoomsChange = vi.fn()
    vi.mocked(archiveRoom).mockResolvedValue(archived)
    render(<RoomsSettingsTab rooms={[room]} bots={[]} plugins={[]} onRoomsChange={onRoomsChange} />)

    fireEvent.click(screen.getByRole('button', { name: 'Archive release' }))

    await waitFor(() => expect(archiveRoom).toHaveBeenCalledWith('existing', true))
    expect(onRoomsChange).toHaveBeenCalledWith([archived])
  })

  it('sets and clears room and per-bot model overrides', async () => {
    const bot = { id: 'bot-1', name: 'Developer', avatarIcon: 'Bot', avatarColor: '#000', isEnabled: true } as BotResponse
    const room: RoomResponse = {
      id: 'existing', name: 'release', maxConsecutiveTurns: 8, createdAt: '2026-11-30T10:00:00Z', turboModeEnabled: false,
      modelIdOverride: 'room-model',
      bots: [{ id: 'bot-1', name: 'Developer', roleDescription: '', avatarIcon: 'Bot', avatarColor: '#000', isEnabled: true, displayOrder: 0, modelIdOverride: 'old-model' }],
    }
    vi.mocked(updateRoom).mockResolvedValue(room)
    vi.mocked(updateRoomBots).mockResolvedValue(room)
    render(<RoomsSettingsTab rooms={[room]} bots={[bot]} plugins={[]} onRoomsChange={vi.fn()} initialEditRoomId="existing" />)

    expect(screen.getByLabelText(/room model override/i)).toHaveValue('room-model')
    fireEvent.change(screen.getByLabelText(/room model override/i), { target: { value: '  ' } })
    fireEvent.change(screen.getByLabelText('Model override for Developer'), { target: { value: ' new-model ' } })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    await waitFor(() => expect(updateRoomBots).toHaveBeenCalledWith('existing', ['bot-1'], { 'bot-1': 'new-model' }))
    expect(updateRoom).toHaveBeenCalledWith('existing', expect.objectContaining({ modelIdOverride: '' }))
  })
})

describe('RoomsSettingsTab automation in the create form', () => {
  it('offers the same two switches as the edit form, both off', () => {
    render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new room/i }))

    // Same accessible names the edit form uses, so one label describes one job everywhere.
    expect(screen.getByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i })).not.toBeChecked()
    expect(screen.getByRole('checkbox', { name: /stall watchdog/i })).not.toBeChecked()
  })

  // WCAG 2.5.3 (Label in Name): an aria-label that does not contain the visible label breaks
  // voice control, so the computed name has to equal what the user reads on screen.
  it('names both automation checkboxes with their visible label', () => {
    render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new room/i }))

    const heartbeat = screen.getByRole('checkbox', { name: /heartbeat: prompt/i })
    const watchdog = screen.getByRole('checkbox', { name: /stall watchdog/i })
    expect(screen.getByText('Heartbeat: prompt the bots on a schedule')).toBeInTheDocument()
    expect(screen.getByText('Stall watchdog: nudge when a reply stalls')).toBeInTheDocument()
    expect(heartbeat).toHaveAccessibleName('Heartbeat: prompt the bots on a schedule')
    expect(watchdog).toHaveAccessibleName('Stall watchdog: nudge when a reply stalls')
  })

  it('seeds the intervals the server falls back to when a switch is turned on', () => {
    render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new room/i }))
    fireEvent.click(screen.getByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i }))

    // RoomAutomationOverride.DefaultHeartbeatMinutes, so the form shows what Resolve would use.
    expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(30)
  })

  it('stores a switch turned on at creation through the same endpoint the edit form uses', async () => {
    const created: RoomResponse = {
      id: 'room-new', name: 'budgeted', maxConsecutiveTurns: 50, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false,
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    vi.mocked(updateRoomAutomation).mockResolvedValue({ ...automationDefaults, heartbeatEnabled: true, heartbeatMinutes: 30 })
    const onRoomsChange = openNewRoomForm()

    fireEvent.click(screen.getByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i }))
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(updateRoomAutomation).toHaveBeenCalledWith('room-new', { heartbeatEnabled: true, heartbeatMinutes: 30 }))
    await waitFor(() => expect(onRoomsChange).toHaveBeenCalledWith([created]))
  })

  it('writes no override when both switches stay off, so appsettings still decides', async () => {
    const created: RoomResponse = {
      id: 'room-plain', name: 'budgeted', maxConsecutiveTurns: 50, createdAt: '2026-11-30T10:00:00Z', bots: [], turboModeEnabled: false,
    }
    vi.mocked(createRoom).mockResolvedValue(created)
    openNewRoomForm()
    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => expect(createRoom).toHaveBeenCalled())
    expect(updateRoomAutomation).not.toHaveBeenCalled()
  })

  it('says a room left with both switches off will not resume on its own', () => {
    render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new room/i }))

    expect(screen.getByText(/will not resume on its own/i)).toBeInTheDocument()
  })
})

describe('RoomsSettingsTab per-room automation', () => {
  it('shows the effective state when a room is opened from the list', async () => {
    vi.mocked(getRoomAutomation).mockResolvedValue(automationDefaults)
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))

    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    const state = automationState()
    expect(state.heartbeat).toBeChecked()
    expect(state.heartbeatMinutes).toHaveValue(15)
    expect(state.watchdog).not.toBeChecked()
  })

  it('shows the same section when the form opens from a deep link', async () => {
    // Regression: the editor opens both from the Edit button and from initialEditRoomId, and the
    // automation load must not live only in the click handler.
    vi.mocked(getRoomAutomation).mockResolvedValue(automationDefaults)
    render(
      <RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} initialEditRoomId="existing" />,
    )

    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    expect(await screen.findByLabelText(/heartbeat interval in minutes/i)).toHaveValue(15)
  })

  it('saves only the toggle a user actually changed', async () => {
    vi.mocked(getRoomAutomation).mockResolvedValue(automationDefaults)
    vi.mocked(updateRoom).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomAutomation).mockResolvedValue({ ...automationDefaults, watchdogEnabled: true })
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))

    fireEvent.click(screen.getByRole('button', { name: /save room/i }))
    await waitFor(() => expect(updateRoom).toHaveBeenCalled())
    expect(updateRoomAutomation).not.toHaveBeenCalled()

    // Saving closes the editor, so the second change needs a fresh open.
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    fireEvent.click(screen.getByRole('checkbox', { name: /stall watchdog/i }))
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    await waitFor(() => expect(updateRoomAutomation).toHaveBeenCalledWith('existing', {
      heartbeatEnabled: true,
      heartbeatMinutes: 15,
      watchdogEnabled: true,
      stallMinutes: 10,
    }, 'v1'))
  })

  it('keeps the room saved and says so when only the automation save fails', async () => {
    vi.mocked(getRoomAutomation).mockResolvedValue(automationDefaults)
    vi.mocked(updateRoom).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomAutomation).mockRejectedValue(new Error('boom'))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))

    fireEvent.click(screen.getByRole('checkbox', { name: /stall watchdog/i }))
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/automation settings were not/i)
    expect(updateRoom).toHaveBeenCalled()
  })

  it('keeps the form open and shows the newer state when another tab saved first', async () => {
    // Issue 577: the save carries the tag of the state the edit started from, so the server can refuse it instead
    // of letting it silently discard the other tab's change. The refusal must not close the form or keep claiming
    // the user's own numbers.
    vi.mocked(getRoomAutomation)
      .mockResolvedValueOnce(automationDefaults)
      .mockResolvedValueOnce({ ...automationDefaults, heartbeatMinutes: 5, etag: 'v2' })
    vi.mocked(updateRoom).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomAutomation).mockRejectedValue(new ApiError('Another change landed first.', 409))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(1))

    fireEvent.change(screen.getByLabelText(/heartbeat interval in minutes/i), { target: { value: '20' } })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/yours was not saved/i))
    expect(updateRoomAutomation).toHaveBeenCalledWith(
      'existing',
      expect.objectContaining({ heartbeatMinutes: 20 }),
      'v1',
    )
    // The reload refetched (2nd call) and the form now shows the newer value, still open so the edit can be redone.
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    expect(screen.getByRole('heading', { name: 'Edit release' })).toBeInTheDocument()
    expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(5)
    expect(screen.getByRole('alert')).toHaveTextContent(/current state is shown/i)
  })

  it('does not claim the current state is shown when the conflict reload fails', async () => {
    vi.mocked(getRoomAutomation)
      .mockResolvedValueOnce(automationDefaults)
      .mockRejectedValueOnce(new Error('offline'))
    vi.mocked(updateRoom).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomAutomation).mockRejectedValue(new ApiError('Another change landed first.', 409))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(1))

    fireEvent.click(screen.getByRole('checkbox', { name: /stall watchdog/i }))
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent(/yours was not saved/i))
    expect(screen.getByRole('alert')).not.toHaveTextContent(/current state is shown/i)
    // The user's own edit stays on screen, so they can retry it once the backend is reachable again.
    expect(screen.getByRole('checkbox', { name: /stall watchdog/i })).toBeChecked()
  })

  it('seeds the default interval when a job is switched on in a quiet room', async () => {
    // Regression for issue 575: an unlisted room reports interval 0, and posting "on at 0" used to answer 400.
    vi.mocked(getRoomAutomation).mockResolvedValue({
      heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0, etag: 'v1',
    })
    vi.mocked(updateRoom).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomAutomation).mockResolvedValue({ heartbeatEnabled: true, heartbeatMinutes: 30, watchdogEnabled: false, stallMinutes: 0, etag: 'v2' })
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))

    expect(screen.queryByLabelText(/heartbeat interval in minutes/i)).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i }))
    expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(30)

    fireEvent.click(screen.getByRole('button', { name: /save room/i }))
    await waitFor(() => expect(updateRoomAutomation).toHaveBeenCalledWith('existing', expect.objectContaining({
      heartbeatEnabled: true,
      heartbeatMinutes: 30,
    }), 'v1'))
  })

  it('hides the interval input while its toggle is off', async () => {
    vi.mocked(getRoomAutomation).mockResolvedValue({ ...automationDefaults, heartbeatEnabled: false })
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))

    await waitFor(() => expect(screen.getByLabelText(/heartbeat: prompt the bots on a schedule/i)).not.toBeChecked())
    expect(screen.queryByLabelText(/heartbeat interval in minutes/i)).not.toBeInTheDocument()
    // Both toggles default off here, so both interval inputs are gated; turning one on reveals its field.
    expect(screen.queryByLabelText(/stall watchdog threshold in minutes/i)).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('checkbox', { name: /stall watchdog/i }))
    expect(screen.getByLabelText(/stall watchdog threshold in minutes/i)).toHaveValue(10)
  })

  it('says the automation state could not be read instead of hiding the section', async () => {
    // Issue 620: the read was swallowed, so a failed GET left the room looking like it had no automation at all.
    vi.mocked(getRoomAutomation).mockRejectedValue(new Error('offline'))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(/automation/i)
    expect(alert).toHaveTextContent(/load|saved|state/i)
    // The controls are not rendered from a state that was never read.
    expect(screen.queryByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i })).not.toBeInTheDocument()
  })

  it('offers a retry that shows the section once the read succeeds', async () => {
    vi.mocked(getRoomAutomation).mockRejectedValueOnce(new Error('offline')).mockResolvedValue(automationDefaults)
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))

    const retry = await screen.findByRole('button', { name: /try again/i })
    fireEvent.click(retry)

    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    expect(await screen.findByLabelText(/heartbeat interval in minutes/i)).toHaveValue(15)
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('drops the retry error and shows the loading notice while the retry is in flight', async () => {
    // Issue 741: the load effect used to clear the section synchronously, which is what made the stale alert
    // disappear. The clearing now lives in the retry itself, so this pins the same observable behaviour.
    let resolveSecond: (value: RoomAutomationState) => void = () => {}
    vi.mocked(getRoomAutomation)
      .mockRejectedValueOnce(new Error('offline'))
      .mockReturnValueOnce(new Promise<RoomAutomationState>((resolve) => { resolveSecond = resolve }))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))

    fireEvent.click(await screen.findByRole('button', { name: /try again/i }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(await screen.findByText(/loading the automation state for this room/i)).toBeInTheDocument()

    resolveSecond(automationDefaults)
    expect(await screen.findByLabelText(/heartbeat interval in minutes/i)).toHaveValue(15)
    expect(screen.queryByText(/loading the automation state/i)).not.toBeInTheDocument()
  })

  it('clears the automation read error when the editor closes', async () => {
    vi.mocked(getRoomAutomation).mockRejectedValue(new Error('offline'))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await screen.findByRole('button', { name: /try again/i })

    fireEvent.click(screen.getByRole('button', { name: /cancel/i }))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    // One read per open, as in the other tests here: closeForm clears the section, so reopening fetches again.
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    expect(await screen.findByRole('button', { name: /try again/i })).toBeInTheDocument()
  })

  it('announces that the automation state is loading instead of showing nothing', async () => {
    // Issue 620, loading state: while the read was in flight the section was simply absent, so opening an editor
    // briefly looked like a room with no automation — the same failure mode as the swallowed error.
    let resolveRead: (value: RoomAutomationState) => void = () => {}
    vi.mocked(getRoomAutomation).mockReturnValue(new Promise<RoomAutomationState>((resolve) => { resolveRead = resolve }))
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))

    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent(/loading the automation state/i)
    expect(screen.queryByRole('checkbox', { name: /heartbeat: prompt the bots on a schedule/i })).not.toBeInTheDocument()

    resolveRead(automationDefaults)
    await waitFor(() => expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(15))
    expect(screen.queryByText(/loading the automation state/i)).not.toBeInTheDocument()
  })

  it('ignores an automation read that lands after the room was switched', async () => {
    // Issue 620, mid-flight switch: the first room's response must not paint the second room's editor, and must
    // not become its save baseline, or saving would send the wrong ETag and the wrong intervals.
    const otherRoom: RoomResponse = {
      id: 'other',
      name: 'archive',
      maxConsecutiveTurns: 8,
      createdAt: '2026-11-30T10:00:00Z',
      bots: [],
      turboModeEnabled: false,
    }
    let resolveFirst: (value: RoomAutomationState) => void = () => {}
    let resolveSecond: (value: RoomAutomationState) => void = () => {}
    vi.mocked(getRoomAutomation)
      .mockReturnValueOnce(new Promise<RoomAutomationState>((resolve) => { resolveFirst = resolve }))
      .mockReturnValueOnce(new Promise<RoomAutomationState>((resolve) => { resolveSecond = resolve }))
    render(<RoomsSettingsTab rooms={[groupRoom, otherRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    fireEvent.click(screen.getByRole('button', { name: 'Edit archive' }))

    resolveSecond({ ...automationDefaults, heartbeatMinutes: 7, etag: 'v2' })
    await waitFor(() => expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(7))

    // The abandoned read lands late; the editor keeps showing the room actually on screen.
    resolveFirst({ ...automationDefaults, heartbeatMinutes: 99, etag: 'v1' })
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(7)

    vi.mocked(updateRoom).mockResolvedValue(otherRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(otherRoom)
    vi.mocked(updateRoomAutomation).mockResolvedValue({ ...automationDefaults, heartbeatMinutes: 20, etag: 'v3' })
    // An untouched form sends no automation write at all, so edit a value: the room and the tag that reach the
    // server are the proof the stale read neither painted the field nor replaced the baseline.
    fireEvent.change(screen.getByLabelText(/heartbeat interval in minutes/i), { target: { value: '20' } })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))
    await waitFor(() => expect(updateRoomAutomation).toHaveBeenCalledWith(
      'other',
      expect.objectContaining({ heartbeatMinutes: 20 }),
      'v2',
    ))
  })

  it('shows the new room loading notice instead of the values read for the previous room', async () => {
    // Issue 744: since #742 the section is cleared by openEditForm, not by the load effect, so nothing else
    // proved that a read which already landed cannot survive into the next room's editor. Dropping that clear
    // would paint room A's intervals while room B is still loading, and CI would stay green.
    const otherRoom: RoomResponse = {
      id: 'other',
      name: 'archive',
      maxConsecutiveTurns: 8,
      createdAt: '2026-11-30T10:00:00Z',
      bots: [],
      turboModeEnabled: false,
    }
    let resolveSecond: (value: RoomAutomationState) => void = () => {}
    vi.mocked(getRoomAutomation)
      .mockResolvedValueOnce({ ...automationDefaults, heartbeatMinutes: 9 })
      .mockReturnValueOnce(new Promise<RoomAutomationState>((resolve) => { resolveSecond = resolve }))
    render(<RoomsSettingsTab rooms={[groupRoom, otherRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(9))

    fireEvent.click(screen.getByRole('button', { name: 'Edit archive' }))
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledTimes(2))
    expect(screen.queryByLabelText(/heartbeat interval in minutes/i)).not.toBeInTheDocument()
    const status = await screen.findByRole('status')
    expect(status).toHaveAttribute('aria-busy', 'true')
    expect(status).toHaveTextContent(/loading the automation state for this room/i)

    resolveSecond({ ...automationDefaults, heartbeatMinutes: 7, etag: 'v2' })
    expect(await screen.findByLabelText(/heartbeat interval in minutes/i)).toHaveValue(7)
  })

  it('reports the failed read for the new room without keeping the previous room section', async () => {
    // Issue 744: the error alert and the section are gated independently, so an error from room B next to room
    // A's values is only prevented by openEditForm clearing both. This pins that combination.
    const otherRoom: RoomResponse = {
      id: 'other',
      name: 'archive',
      maxConsecutiveTurns: 8,
      createdAt: '2026-11-30T10:00:00Z',
      bots: [],
      turboModeEnabled: false,
    }
    vi.mocked(getRoomAutomation)
      .mockResolvedValueOnce({ ...automationDefaults, heartbeatMinutes: 9 })
      .mockRejectedValueOnce(new Error('offline'))
    render(<RoomsSettingsTab rooms={[groupRoom, otherRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    await waitFor(() => expect(screen.getByLabelText(/heartbeat interval in minutes/i)).toHaveValue(9))

    fireEvent.click(screen.getByRole('button', { name: 'Edit archive' }))
    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(/automation/i)
    expect(screen.queryByLabelText(/heartbeat interval in minutes/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/loading the automation state/i)).not.toBeInTheDocument()
  })
})

// Issue 581: the two automation texts become editable per room. The server answers with the text that is actually
// in effect (room's own, else appsettings, else the app default), so the form prefills with it and only sends a text
// the operator touched - an untouched field must not silently pin a copy of the default into the override row.
describe('RoomsSettingsTab automation texts', () => {
  // Both jobs are on here, because a text field is hidden while its job is off (asserted separately below).
  const withTexts: RoomAutomationState = {
    ...automationDefaults,
    watchdogEnabled: true,
    heartbeatPrompt: 'check the board and reply IDLE: if clear',
    watchdogMessage: 'the room is stuck IDLE: NEEDS-USER:',
  }

  function openWith(state: RoomAutomationState) {
    vi.mocked(getRoomAutomation).mockResolvedValue(state)
    vi.mocked(updateRoom).mockResolvedValue(groupRoom)
    vi.mocked(updateRoomBots).mockResolvedValue(groupRoom)
    render(<RoomsSettingsTab rooms={[groupRoom]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
  }

  it('prefills both texts with what the room would actually send', async () => {
    openWith(withTexts)
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))

    expect(screen.getByLabelText(/heartbeat prompt text/i)).toHaveValue('check the board and reply IDLE: if clear')
    expect(screen.getByLabelText(/stall watchdog message text/i)).toHaveValue('the room is stuck IDLE: NEEDS-USER:')
  })

  it('hides a text field while its job is off, as it does for the interval', async () => {
    // automationDefaults has the watchdog off, so its text is not something the room would ever post.
    openWith({ ...automationDefaults, heartbeatPrompt: 'a prompt IDLE:' })
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))

    expect(screen.getByLabelText(/heartbeat prompt text/i)).toBeInTheDocument()
    expect(screen.queryByLabelText(/stall watchdog message text/i)).not.toBeInTheDocument()
  })

  it('sends only the text the operator changed', async () => {
    openWith(withTexts)
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    vi.mocked(updateRoomAutomation).mockResolvedValue(withTexts)

    fireEvent.change(screen.getByLabelText(/heartbeat prompt text/i), {
      target: { value: 'ask for a status IDLE:' },
    })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    await waitFor(() => expect(updateRoomAutomation).toHaveBeenCalledWith('existing', {
      heartbeatEnabled: true,
      heartbeatMinutes: 15,
      watchdogEnabled: true,
      stallMinutes: 10,
      heartbeatPrompt: 'ask for a status IDLE:',
    }, 'v1'))
  })

  it('saves a text change alone, without touching the switches', async () => {
    openWith(withTexts)
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    vi.mocked(updateRoomAutomation).mockResolvedValue(withTexts)

    fireEvent.change(screen.getByLabelText(/stall watchdog message text/i), {
      target: { value: 'still stuck IDLE: NEEDS-USER:' },
    })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    // The untouched heartbeat text must not be re-sent: sending it would pin today's default into the override row.
    await waitFor(() => expect(updateRoomAutomation).toHaveBeenCalledWith('existing', {
      heartbeatEnabled: true,
      heartbeatMinutes: 15,
      watchdogEnabled: true,
      stallMinutes: 10,
      watchdogMessage: 'still stuck IDLE: NEEDS-USER:',
    }, 'v1'))
  })

  it('restores the default text when the field is emptied', async () => {
    // Blank is the request that means "no text of mine": the server clears the override so appsettings decides
    // again, which is why the field must send "" rather than omit the key.
    openWith(withTexts)
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    vi.mocked(updateRoomAutomation).mockResolvedValue(withTexts)

    fireEvent.change(screen.getByLabelText(/heartbeat prompt text/i), { target: { value: '' } })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    await waitFor(() =>
      expect(updateRoomAutomation).toHaveBeenCalledWith(
        'existing',
        expect.objectContaining({ heartbeatPrompt: '' }),
        'v1',
      ),
    )
  })

  it('says which marker a rejected text lost, instead of a generic save failure', async () => {
    // A 400 from the marker validation is actionable text the operator can fix; the generic message would hide it.
    openWith(withTexts)
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    vi.mocked(updateRoomAutomation).mockRejectedValue(
      new ApiError('Heartbeat prompt must contain IDLE:, because the automation reads it back from the replies.', 400),
    )

    fireEvent.change(screen.getByLabelText(/heartbeat prompt text/i), { target: { value: 'do the repo check' } })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/must contain IDLE:/i)
    // The form stays open with the draft, so the fix is a keystroke away.
    expect(screen.getByRole('heading', { name: 'Edit release' })).toBeInTheDocument()
    expect(screen.getByLabelText(/heartbeat prompt text/i)).toHaveValue('do the repo check')
  })

  it('keeps a generic automation failure message for a non-validation error', async () => {
    // Regression guard for the branch above: an unreachable backend must still read as "not saved".
    openWith(withTexts)
    await waitFor(() => expect(getRoomAutomation).toHaveBeenCalledWith('existing'))
    vi.mocked(updateRoomAutomation).mockRejectedValue(new Error('boom'))

    fireEvent.change(screen.getByLabelText(/heartbeat prompt text/i), { target: { value: 'a new prompt IDLE:' } })
    fireEvent.click(screen.getByRole('button', { name: /save room/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/automation settings were not/i)
  })
})

// Issue 717: the action resolves at answer time, so the write-back must use the current
// list. A room created in another window while the dialog was open must survive.
describe('room delete against a list refreshed while the dialog is open (issue 717)', () => {
  const room = (id: string, name: string): RoomResponse => ({
    id,
    name,
    maxConsecutiveTurns: 6,
    createdAt: '2026-11-30T10:00:00Z',
    bots: [],
    turboModeEnabled: false,
  })

  const tab = (rooms: RoomResponse[], onRoomsChange: (rooms: RoomResponse[]) => void) => (
    <ConfirmProvider>
      <RoomsSettingsTab rooms={rooms} bots={[]} plugins={[]} onRoomsChange={onRoomsChange} />
    </ConfirmProvider>
  )

  it('writes back the refreshed list instead of the one from the render that opened the dialog', async () => {
    vi.mocked(deleteRoom).mockResolvedValue(undefined)
    const onRoomsChange = vi.fn()
    const { rerender } = render(tab([room('r-1', 'release'), room('r-2', 'archive')], onRoomsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')

    // Another window deleted `archive` and created `audit` while this dialog was open.
    rerender(tab([room('r-1', 'release'), room('r-3', 'audit')], onRoomsChange))

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    // The second argument is the backup opt-in; this test never confirms one, so it must be
    // the empty snapshot that keeps every copy (#598).
    expect(deleteRoom).toHaveBeenCalledWith('r-1', [])
    expect(onRoomsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'r-3' })])
  })

  // Issue 598: backups are snapshots, so what a delete erases stays readable in them. The
  // opt-in has to be reachable from this dialog, and it must send exactly the names the
  // listing showed - never a path, and never a copy taken after the question was asked.
  it('sends the confirmed backup names when the user opts in to erasing them', async () => {
    vi.mocked(deleteRoom).mockResolvedValue(undefined)
    vi.mocked(fetchBackupCopies).mockResolvedValue({ count: 2, newestUtc: 1, names: ['mafbot-20261201-100000.db', 'mafbot-20261202-100000.db'] })
    const onRoomsChange = vi.fn()
    // Two rooms: the delete button is disabled for the last remaining one, so a single-room
    // list would never open the dialog this flow starts from.
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], onRoomsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const firstDialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(firstDialog).getByRole('button', { name: 'Delete room' }))

    const secondDialog = await screen.findByRole('alertdialog', { name: /also delete 2 backup copies/i })
    fireEvent.click(within(secondDialog).getByRole('button', { name: 'Delete backup copies' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(deleteRoom).toHaveBeenCalledWith('r-1', ['mafbot-20261201-100000.db', 'mafbot-20261202-100000.db'])
  })

  // Declining the second question must erase nothing: the room delete goes through with an
  // empty snapshot, which is what keeps every copy on the server side.
  it('keeps every backup copy when the user declines the opt-in', async () => {
    vi.mocked(deleteRoom).mockResolvedValue(undefined)
    vi.mocked(fetchBackupCopies).mockResolvedValue({ count: 1, newestUtc: 1, names: ['mafbot-20261201-100000.db'] })
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], vi.fn()))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const firstDialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(firstDialog).getByRole('button', { name: 'Delete room' }))

    const secondDialog = await screen.findByRole('alertdialog', { name: /also delete 1 backup copy/i })
    fireEvent.click(within(secondDialog).getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(deleteRoom).toHaveBeenCalledWith('r-1', [])
  })

  // A failing listing must not block a delete the user already confirmed, and must never
  // silently erase anything.
  it('keeps every backup copy when the listing cannot be read', async () => {
    vi.mocked(deleteRoom).mockResolvedValue(undefined)
    vi.mocked(fetchBackupCopies).mockRejectedValue(new Error('offline'))
    const onRoomsChange = vi.fn()
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], onRoomsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(deleteRoom).toHaveBeenCalledWith('r-1', [])
    // The 717 guarantee: the write-back is the current list minus the deleted room.
    expect(onRoomsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'r-2' })])
  })

  // Issue 1071: the delete succeeded, so the list has to refresh either way - but a backup copy
  // the server could not remove stays readable, and that must be said here rather than swallowed.
  it('warns that the deleted text is still readable when a backup copy survived the delete', async () => {
    vi.mocked(deleteRoom).mockResolvedValue({ backupCopiesKept: 1 })
    const onRoomsChange = vi.fn()
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], onRoomsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))

    // The dialog shows its own "Working…" status while the delete runs, so the warning is read
    // after it closes rather than grabbed from whichever role="status" node is on screen first.
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    const notice = screen.getByRole('status')
    expect(notice).toHaveTextContent(
      '1 backup copy could not be deleted. What you deleted is still readable in it.',
    )
    expect(onRoomsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'r-2' })])
  })

  // Issue 1076 AC3: the row that was deleted disappears in the same commit as the warning, so the
  // live region is the only surviving trace of the failure - and a region inserted *with* its text is
  // not announced reliably. This asserts the mechanism: a region that is already in the DOM changes text.
  it('announces the kept backup copy by changing an already-mounted status region', async () => {
    vi.mocked(deleteRoom).mockResolvedValue({ backupCopiesKept: 1 })
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], vi.fn()))

    const region = screen.getByRole('status')
    expect(region).toBeEmptyDOMElement()

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(screen.getByRole('status')).toBe(region)
    expect(region).toHaveTextContent(
      '1 backup copy could not be deleted. What you deleted is still readable in it.',
    )
  })

  // Issue 1076 (supervisor's defect 1): ConfirmDialog resolves confirm() as soon as the user closes it
  // while the delete is in flight, so `setDeleteNotice(answer.notice)` after the await read null and the
  // warning was lost - worse than before the fix, because the user sees a plain success.
  it('shows the backup warning when the dialog is closed before the delete answers', async () => {
    let releaseDelete!: () => void
    vi.mocked(deleteRoom).mockReturnValue(
      new Promise<{ backupCopiesKept: number }>((resolve) => {
        releaseDelete = () => resolve({ backupCopiesKept: 1 })
      }),
    )
    const onRoomsChange = vi.fn()
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], onRoomsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))
    // While the request runs the dismiss button is labelled Close; clicking it settles the confirm.
    fireEvent.click(await screen.findByRole('button', { name: 'Close' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    releaseDelete()
    expect(await screen.findByText(
      '1 backup copy could not be deleted. What you deleted is still readable in it.',
    )).toBeInTheDocument()
  })

  // Issue 1076 (supervisor's defect 2): handleDelete wrote answer.notice unconditionally, so cancelling a
  // second delete wiped a warning that was still on screen. The action clears the old one; a cancel must not.
  it('keeps the warning on screen when the user cancels the next delete', async () => {
    vi.mocked(deleteRoom)
      .mockResolvedValueOnce({ backupCopiesKept: 1 })
      .mockResolvedValue({ backupCopiesKept: 0 })
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], vi.fn()))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const firstDialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(firstDialog).getByRole('button', { name: 'Delete room' }))
    const warning = await screen.findByText(/backup copy could not be deleted/)
    // The exact text, read now: `warning` is the live region itself, so reading it again after the
    // second delete would compare an emptied node with its own emptied value.
    const warningText = warning.textContent ?? ''
    expect(warningText).toContain('backup copy could not be deleted')

    fireEvent.click(screen.getByRole('button', { name: 'Delete archive' }))
    // Named query: the first dialog must already be gone, otherwise this would silently click Cancel on it.
    const secondDialog = await screen.findByRole('alertdialog', { name: /Delete the room archive/i })
    fireEvent.click(within(secondDialog).getByRole('button', { name: 'Cancel' }))
    // A macrotask boundary: the write that wipes the notice happens in the continuation of `await confirm`.
    await new Promise<void>((resolve) => { setTimeout(resolve, 0) })
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(screen.getByRole('status')).toHaveTextContent(warningText)
    expect(deleteRoom).toHaveBeenCalledTimes(1)
  })

  // The normal answer (#1071 AC4 / #1076 AC4): nothing survived, so the region stays empty. It is now
  // mounted all the time, which is what makes it a live region - so silence is asserted as empty text
  // rather than as an absent node.
  it('stays silent when the delete erased every backup copy it was asked to', async () => {
    vi.mocked(deleteRoom).mockResolvedValue({ backupCopiesKept: 0 })
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], vi.fn()))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(screen.getByRole('status')).toBeEmptyDOMElement()
  })

  // Issue 1076, found in @UxUiDesigner's review: the list's region is not rendered while the editor form is
  // open, and neither openCreateForm nor openEditForm cleared the warning - so it came back untouched when the
  // form closed and read as "the edit erased a backup copy", for an action the user never took.
  it('drops the backup warning when the user opens the room editor', async () => {
    vi.mocked(deleteRoom).mockResolvedValue({ backupCopiesKept: 1 })
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], vi.fn()))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    const warning = screen.getByRole('status', { name: 'Room action results' }).textContent ?? ''
    expect(warning).toContain('backup copy could not be deleted')

    fireEvent.click(screen.getByRole('button', { name: 'Edit release' }))
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByLabelText(/room name/i)).not.toBeInTheDocument())

    expect(screen.getByRole('status', { name: 'Room action results' })).toBeEmptyDOMElement()
  })

  // Same for a new room: opening the blank form is not a delete, so it must not inherit the last one's warning.
  it('drops the backup warning when the user starts a new room', async () => {
    vi.mocked(deleteRoom).mockResolvedValue({ backupCopiesKept: 2 })
    render(tab([room('r-1', 'release'), room('r-2', 'archive')], vi.fn()))

    fireEvent.click(screen.getByRole('button', { name: 'Delete release' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete room' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(screen.getByRole('status', { name: 'Room action results' })).toHaveTextContent(
      '2 backup copies could not be deleted. What you deleted is still readable in them.',
    )

    fireEvent.click(screen.getByRole('button', { name: 'New Room' }))
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByLabelText(/room name/i)).not.toBeInTheDocument())

    expect(screen.getByRole('status', { name: 'Room action results' })).toBeEmptyDOMElement()
  })
})
