import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { SettingsGeneralTab } from './SettingsGeneralTab'

function setupFetch(rooms: { id: string, name: string, isDirect: boolean }[] = [], allowedRoomIds: string[] = []) {
  const bridge = {
    enabled: false,
    writeEnabled: false,
    tokenConfigured: false,
    secretUnreadable: false,
    boundRoomId: null,
    allowedChatIds: [],
    allowedRoomIds,
    pairingCodeActive: false,
  }
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    if (url.endsWith('/api/rooms')) {
      return new Response(JSON.stringify(rooms), { headers: { 'Content-Type': 'application/json' } })
    }
    if (url.endsWith('/api/app-settings')) {
      const body = init?.method === 'PUT' ? String(init.body) : '{"keepAwakeEnabled":false,"automationEnabled":false}'
      return new Response(body, {
        headers: { 'Content-Type': 'application/json' },
      })

    }
    if (url.endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT') {
      Object.assign(bridge, JSON.parse(String(init.body)))
    }
    return new Response(JSON.stringify(bridge), {
      headers: { 'Content-Type': 'application/json' },
    })
  })
}

it('loads and saves the keep-awake setting', async () => {
  const fetchMock = setupFetch()
  render(<SettingsGeneralTab />)
  const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
  await waitFor(() => expect(checkbox).toBeEnabled())
  expect(checkbox).not.toBeChecked()

  fireEvent.click(checkbox)

  await waitFor(() => expect(checkbox).toBeChecked())
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
  expect(put?.[1]?.body).toBe('{"keepAwakeEnabled":true}')
  fetchMock.mockRestore()
})

it('keeps Telegram room runs off by default and saves the separate write switch', async () => {
  const fetchMock = setupFetch()
  render(<SettingsGeneralTab />)

  const bridgeEnabled = await screen.findByRole('checkbox', { name: /enable telegram bridge/i })
  const writeEnabled = screen.getByRole('checkbox', { name: /allow telegram messages to start room runs/i })
  expect(writeEnabled).not.toBeChecked()
  expect(writeEnabled).toBeDisabled()

  fireEvent.click(bridgeEnabled)
  await waitFor(() => expect(writeEnabled).toBeEnabled())
  fireEvent.click(writeEnabled)
  fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

  await waitFor(() => {
    const put = fetchMock.mock.calls.find(([url, init]) =>
      String(url).endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT')
    expect(put?.[1]?.body).toContain('"writeEnabled":true')
  })
  fetchMock.mockRestore()
})

it('shows allowed rooms next to the bound room and saves the selection', async () => {
  const fetchMock = setupFetch([
    { id: 'room-a', name: 'Alpha', isDirect: false },
    { id: 'room-b', name: 'Beta', isDirect: false },
  ], ['room-a'])
  render(<SettingsGeneralTab />)

  const alpha = await screen.findByRole('checkbox', { name: /alpha/i })
  const beta = screen.getByRole('checkbox', { name: /beta/i })
  expect(alpha).toBeChecked()
  expect(beta).not.toBeChecked()
  fireEvent.click(beta)
  fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

  await waitFor(() => {
    const put = fetchMock.mock.calls.find(([url, init]) =>
      String(url).endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT')
    expect(JSON.parse(String(put?.[1]?.body)).allowedRoomIds).toEqual(['room-a', 'room-b'])
  })
  fetchMock.mockRestore()
})

/** JSON answer with the shape the tab's `Promise.all` needs (app settings, bridge, rooms). */
function jsonAnswer(status: number, body: unknown) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function answerOtherEndpoints(input: string, init?: RequestInit) {
  const url = String(input)
  if (url.endsWith('/api/rooms')) return jsonAnswer(200, [])
  if (url.endsWith('/api/chat-bridge/telegram')) {
    return jsonAnswer(200, {
      enabled: false,
      writeEnabled: false,
      tokenConfigured: false,
      secretUnreadable: false,
      boundRoomId: null,
      allowedChatIds: [],
      allowedRoomIds: [],
      pairingCodeActive: false,
      ...JSON.parse(String(init?.body ?? '{}')),
    })
  }
  return jsonAnswer(200, {})
}

describe('General settings load states (issue 831)', () => {
  it('labels the pending state instead of claiming an unchecked keep-awake value', async () => {
    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => { release = resolve })
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      await gate
      if (String(input).endsWith('/api/app-settings') && init?.method !== 'PUT') {
        return jsonAnswer(200, { keepAwakeEnabled: true, automationEnabled: false })
      }
      return answerOtherEndpoints(String(input), init)
    })

    render(<SettingsGeneralTab />)
    const checkbox = screen.getByRole('checkbox', { name: /keep windows awake/i })
    // While the request is in flight the control is not merely "false": the user must be told it is loading.
    expect(checkbox).toBeDisabled()
    expect(screen.getByRole('status')).toHaveTextContent(/loading/i)
    const describedBy = checkbox.getAttribute('aria-describedby')
    expect(describedBy).toBeTruthy()
    expect(document.getElementById(describedBy as string)).toHaveTextContent(/loading/i)

    release()
    await waitFor(() => expect(checkbox).toBeEnabled())
    expect(checkbox).toBeChecked()
    fetchMock.mockRestore()
  })

  it('offers a working Retry after a failed load instead of a permanently dead checkbox', async () => {
    let loadFails = true
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      if (String(input).endsWith('/api/app-settings') && init?.method !== 'PUT') {
        return loadFails
          ? jsonAnswer(503, { error: 'The settings store is still starting up.' })
          : jsonAnswer(200, { keepAwakeEnabled: true, automationEnabled: false })
      }
      return answerOtherEndpoints(String(input), init)
    })

    render(<SettingsGeneralTab />)
    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    expect(await screen.findByRole('alert')).toHaveTextContent(/start/i)
    expect(checkbox).toBeDisabled()

    const retry = screen.getByRole('button', { name: /retry/i })
    loadFails = false
    fireEvent.click(retry)

    await waitFor(() => expect(checkbox).toBeEnabled())
    expect(checkbox).toBeChecked()
    expect(screen.queryByRole('alert')).toBeNull()
    const appSettingsGets = fetchMock.mock.calls.filter(
      ([url, init]) => String(url).endsWith('/api/app-settings') && init?.method !== 'PUT')
    expect(appSettingsGets).toHaveLength(2)
    fetchMock.mockRestore()
  })

  it('restores the previous value and surfaces the server reason when saving fails', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      if (String(input).endsWith('/api/app-settings')) {
        return init?.method === 'PUT'
          ? jsonAnswer(403, { error: 'Keep-awake is locked by the administrator approval policy.' })
          : jsonAnswer(200, { keepAwakeEnabled: true, automationEnabled: false })
      }
      return answerOtherEndpoints(String(input), init)
    })

    render(<SettingsGeneralTab />)
    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    await waitFor(() => expect(checkbox).toBeChecked())

    fireEvent.click(checkbox)

    const alert = await screen.findByRole('alert')
    // The backend's reason must reach the user, as it does in the other settings tabs.
    expect(alert).toHaveTextContent(/administrator approval policy/i)
    await waitFor(() => expect(checkbox).toBeChecked())
    fetchMock.mockRestore()
  })
})

type LoadEndpoint = 'app-settings' | 'chat-bridge' | 'rooms'

// Issue 830: what an administrator pinned has to be stated here, where the user goes to change settings,
// and must not be invented client-side. The answers come from the same GET that carries keep-awake.
describe('administrator-managed settings card (issue 830)', () => {
  function setupLockedKeys(body: Record<string, unknown>) {
    return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      if (String(input).endsWith('/api/app-settings')) {
        return init?.method === 'PUT'
          ? jsonAnswer(200, String(init.body))
          : jsonAnswer(200, body)
      }
      return answerOtherEndpoints(String(input), init)
    })
  }

  it('names each managed setting and the value the backend enforces', async () => {
    const fetchMock = setupLockedKeys({
      keepAwakeEnabled: false,
      automationEnabled: false,
      lockedKeys: ['Approval:MinimumPolicy', 'TurboMode:Allowed'],
      approvalEffectiveMinimumPolicy: 'Always',
    })
    render(<SettingsGeneralTab />)

    const card = await screen.findByRole('region', { name: /administrator-managed settings/i })
    expect(within(card).getByText('Approval policy')).toBeInTheDocument()
    expect(within(card).getByText(/your organization sets the minimum approval policy/i)).toHaveTextContent(
      /currently enforced: Always/i,
    )
    expect(within(card).getByText('Turbo Mode')).toBeInTheDocument()
    expect(within(card).getByText(/your organization does not allow turbo mode/i)).toBeInTheDocument()
    fetchMock.mockRestore()
  })

  it('renders nothing for an install that locks nothing', async () => {
    const fetchMock = setupLockedKeys({
      keepAwakeEnabled: false,
      automationEnabled: false,
      lockedKeys: [],
      approvalEffectiveMinimumPolicy: null,
    })
    render(<SettingsGeneralTab />)

    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    await waitFor(() => expect(checkbox).toBeEnabled())
    expect(screen.queryByRole('region', { name: /administrator-managed settings/i })).toBeNull()
    fetchMock.mockRestore()
  })

  it('claims no lock when the read failed, rather than implying the install is unrestricted', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      if (String(input).endsWith('/api/app-settings') && init?.method !== 'PUT') {
        return jsonAnswer(503, { error: 'The settings store is still starting up.' })
      }
      return answerOtherEndpoints(String(input), init)
    })
    render(<SettingsGeneralTab />)

    expect(await screen.findByRole('alert')).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: /administrator-managed settings/i })).toBeNull()
    fetchMock.mockRestore()
  })
})

/** Each load answers 200 unless its flag is set; the flags stay mutable so a Retry can be made to succeed. */
function setupLoadFailure(failing: Partial<Record<LoadEndpoint, boolean>>, rooms: { id: string, name: string, isDirect: boolean }[] = []) {
  const state: Record<LoadEndpoint, boolean> = { 'app-settings': false, 'chat-bridge': false, rooms: false, ...failing }
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    if (url.endsWith('/api/rooms')) {
      return state.rooms
        ? jsonAnswer(500, { error: 'The room list is unavailable.' })
        : jsonAnswer(200, rooms)
    }
    if (url.endsWith('/api/app-settings')) {
      const body = init?.method === 'PUT' ? String(init.body) : '{"keepAwakeEnabled":true,"automationEnabled":false}'
      return state['app-settings'] && init?.method !== 'PUT'
        ? jsonAnswer(503, { error: 'The settings store is still starting up.' })
        : jsonAnswer(200, JSON.parse(body))
    }
    if (url.endsWith('/api/chat-bridge/telegram') && init?.method !== 'PUT' && state['chat-bridge']) {
      return jsonAnswer(502, { error: 'Telegram bridge settings are unavailable.' })
    }
    return answerOtherEndpoints(url, init)
  })
  return { fetchMock, state }
}

// Issue 833: the three reads are independent, so one rejected GET must not disable or hide the sections that answered.
// Constraint shared with the existing tests above: only ONE role="status" and ONE role="alert" may be in the tree at a
// time, so failed reads report an alert per section while the pending state keeps the single #832 status line.
describe('General settings partial load states (issue 833)', () => {
  it('keeps keep-awake and the bridge card working when only the room list fails', async () => {
    const { fetchMock, state } = setupLoadFailure({ rooms: true }, [{ id: 'room-a', name: 'Alpha', isDirect: false }])
    render(<SettingsGeneralTab />)

    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    await waitFor(() => expect(checkbox).toBeEnabled())
    expect(checkbox).toBeChecked()
    expect(await screen.findByRole('checkbox', { name: /enable telegram bridge/i })).toBeEnabled()

    expect(await screen.findByRole('alert')).toHaveTextContent(/room/i)
    // A failed read must not be rendered as "there are no rooms".
    expect(screen.queryByText(/no rooms available/i)).toBeNull()

    state.rooms = false
    fireEvent.click(screen.getByRole('button', { name: /retry/i }))
    expect(await screen.findByRole('checkbox', { name: /alpha/i })).not.toBeChecked()
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    fetchMock.mockRestore()
  })

  it('keeps keep-awake working when only the Telegram bridge settings fail', async () => {
    const { fetchMock, state } = setupLoadFailure({ 'chat-bridge': true })
    render(<SettingsGeneralTab />)

    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    await waitFor(() => expect(checkbox).toBeEnabled())
    expect(checkbox).toBeChecked()
    // The card the user needs in order to fix the problem must still be there, not hidden.
    expect(screen.getByRole('heading', { name: /telegram bridge/i })).toBeTruthy()
    expect(await screen.findByRole('alert')).toHaveTextContent(/telegram/i)

    state['chat-bridge'] = false
    fireEvent.click(screen.getByRole('button', { name: /retry/i }))
    expect(await screen.findByRole('checkbox', { name: /enable telegram bridge/i })).toBeEnabled()
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    fetchMock.mockRestore()
  })

  it('keeps the bridge card working when only the app settings fail', async () => {
    const { fetchMock, state } = setupLoadFailure({ 'app-settings': true })
    render(<SettingsGeneralTab />)

    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    expect(checkbox).toBeDisabled()
    expect(await screen.findByRole('alert')).toHaveTextContent(/start/i)
    // The unrelated section loaded fine, so it must be usable, not gone.
    const bridgeEnabled = screen.getByRole('checkbox', { name: /enable telegram bridge/i })
    expect(bridgeEnabled).toBeEnabled()

    state['app-settings'] = false
    fireEvent.click(screen.getByRole('button', { name: /retry/i }))
    await waitFor(() => expect(checkbox).toBeEnabled())
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    fetchMock.mockRestore()
  })

  // The rooms alert lived only inside the bridge card, so a room-list failure that lands while the bridge
  // request is still in flight was invisible and unretryable.
  it('surfaces the room-list failure even while the bridge card is still loading', async () => {
    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => { release = resolve })
    let roomsFails = true
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.endsWith('/api/rooms')) {
        return roomsFails
          ? jsonAnswer(500, { error: 'The room list is unavailable.' })
          : jsonAnswer(200, [{ id: 'room-a', name: 'Alpha', isDirect: false }])
      }
      if (url.endsWith('/api/chat-bridge/telegram') && init?.method !== 'PUT') await gate
      return answerOtherEndpoints(url, init)
    })

    render(<SettingsGeneralTab />)
    const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
    await waitFor(() => expect(checkbox).toBeEnabled())
    expect(await screen.findByRole('alert')).toHaveTextContent(/room/i)
    expect(screen.getByRole('button', { name: /retry/i })).toBeTruthy()
    expect(screen.queryByText(/no rooms available/i)).toBeNull()

    roomsFails = false
    fireEvent.click(screen.getByRole('button', { name: /retry/i }))
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())

    release()
    await screen.findByRole('checkbox', { name: /enable telegram bridge/i })
    fetchMock.mockRestore()
  })
})

// Issue 965: the card was unreadable in dark mode because `bg-slate-900` is re-mapped to a near-white value while
// `text-white` is pinned to white. jsdom never resolves those CSS variables, so the tests below pin the CONTRACT of
// the fix - which tokens and which composition are used - and cannot themselves measure the rendered contrast.
describe('Telegram bridge card in dark mode (issue 965)', () => {
  it('renders Save bridge with the primary-button style used by the other settings tabs', async () => {
    const fetchMock = setupFetch()
    render(<SettingsGeneralTab />)

    const save = await screen.findByRole('button', { name: /save bridge/i })
    expect(save).toHaveClass('bg-indigo-600', 'text-white', 'disabled:opacity-60')
    // The regression itself: this surface flips to #f8fafc under the dark theme.
    expect(save).not.toHaveClass('bg-slate-900')
    fetchMock.mockRestore()
  })

  it('keeps Save bridge focusable (aria-disabled) while saving, so a slow save cannot queue a second one', async () => {
    let release: () => void = () => {}
    const gate = new Promise<void>((resolve) => { release = resolve })
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      if (String(input).endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT') await gate
      return answerOtherEndpoints(String(input), init)
    })
    render(<SettingsGeneralTab />)

    fireEvent.click(await screen.findByRole('checkbox', { name: /enable telegram bridge/i }))
    const save = screen.getByRole('button', { name: /save bridge/i })
    save.focus()
    fireEvent.click(save)

    const puts = () => fetchMock.mock.calls.filter(
      ([input, init]) => init?.method === 'PUT' && String(input).endsWith('/api/chat-bridge/telegram'),
    ).length
    const saving = await screen.findByRole('button', { name: /saving/i })
    expect(saving).not.toBeDisabled()
    expect(saving).toHaveAttribute('aria-disabled', 'true')
    expect(saving).toHaveFocus()
    fireEvent.click(saving)
    expect(puts()).toBe(1)
    release()
    await screen.findByRole('button', { name: /save bridge/i })
    expect(puts()).toBe(1)
    fetchMock.mockRestore()
  })

  it('gives the bound-room select explicit tokens so its options stay readable on dark', async () => {
    const fetchMock = setupFetch([{ id: 'room-a', name: 'Alpha', isDirect: false }])
    render(<SettingsGeneralTab />)

    const select = await screen.findByRole('combobox', { name: /bound room/i })
    expect(select).toHaveClass('bg-white', 'text-slate-900')
    expect(within(select).getByRole('option', { name: 'Alpha' })).toBeTruthy()
    fetchMock.mockRestore()
  })

  it('shows a caution for write access without folding it into the checkbox name', async () => {
    const fetchMock = setupFetch()
    render(<SettingsGeneralTab />)

    // Exact-name query: the caution text must not be part of the accessible name.
    const write = await screen.findByRole('checkbox', { name: 'Allow Telegram messages to start room runs' })
    const describedBy = write.getAttribute('aria-describedby')
    expect(describedBy).toBeTruthy()
    expect(document.getElementById(describedBy as string)).toHaveTextContent(/caution/i)
    fetchMock.mockRestore()
  })

  it('explains pairing under Allowed chat IDs without folding it into the field name', async () => {
    const fetchMock = setupFetch()
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    const describedBy = field.getAttribute('aria-describedby')
    expect(describedBy).toBeTruthy()
    expect(document.getElementById(describedBy as string)).toHaveTextContent(/pairing code/i)
    fetchMock.mockRestore()
  })

  it('aligns every checkbox in the card on the same size and shrink rule', async () => {
    const fetchMock = setupFetch([{ id: 'room-a', name: 'Alpha', isDirect: false }])
    render(<SettingsGeneralTab />)

    const bridgeEnabled = await screen.findByRole('checkbox', { name: /enable telegram bridge/i })
    fireEvent.click(bridgeEnabled)
    const alpha = await screen.findByRole('checkbox', { name: /alpha/i })
    const write = screen.getByRole('checkbox', { name: /allow telegram messages/i })
    for (const box of [bridgeEnabled, write, alpha]) {
      expect(box).toHaveClass('h-4', 'w-4', 'shrink-0')
    }
    fetchMock.mockRestore()
  })
})

// Issue 966: `/pair` writes the chat ID on the SERVER only (ChatBridgeProcessing.cs:258) while this form kept its own
// copy of the list from the mount-time GET and always sent it, so saving after a pairing silently deleted the chat.
// The mock below enforces the real contract: PUT replaces the list only when the field is present
// (ChatBridgeEndpoints.cs:92), and the pairing is consumed by the server between two client requests.
describe('Telegram pairing survives a later save (issue 966)', () => {
  const PAIRED_CHAT_ID = 424242

  function setupBridgeServer(initialChatIds: number[] = []) {
    const server = { allowedChatIds: initialChatIds, pairingPending: false, failNextPut: false }
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = String(input)
      // The chat sends `/pair CODE` asynchronously: it lands before the next request this client makes.
      if (server.pairingPending) {
        server.pairingPending = false
        server.allowedChatIds = [...server.allowedChatIds, PAIRED_CHAT_ID]
      }
      if (url.endsWith('/api/rooms')) return jsonAnswer(200, [])
      if (url.endsWith('/api/app-settings')) {
        const body = init?.method === 'PUT' ? String(init.body) : '{"keepAwakeEnabled":false,"automationEnabled":false}'
        return jsonAnswer(200, JSON.parse(body))
      }
      if (url.endsWith('/api/chat-bridge/telegram/pairing-code')) {
        server.pairingPending = true
        return jsonAnswer(200, { code: 'PAIRME', expiresAt: new Date(Date.now() + 600_000).toISOString() })
      }
      if (url.endsWith('/api/chat-bridge/telegram')) {
        if (init?.method === 'PUT') {
          if (server.failNextPut) {
            server.failNextPut = false
            return jsonAnswer(503, { detail: 'temporarily unavailable' })
          }
          const sent = JSON.parse(String(init.body)) as { allowedChatIds?: number[] }
          if (sent.allowedChatIds !== undefined) server.allowedChatIds = sent.allowedChatIds
        }
        return jsonAnswer(200, {
          enabled: true,
          writeEnabled: false,
          tokenConfigured: true,
          secretUnreadable: false,
          boundRoomId: null,
          allowedChatIds: server.allowedChatIds,
          allowedRoomIds: [],
          pairingCodeActive: false,
        })
      }
      return jsonAnswer(200, {})
    })
    return { fetchMock, server }
  }

  it('keeps a chat paired after the form loaded when Save bridge is clicked', async () => {
    const { fetchMock, server } = setupBridgeServer([])
    render(<SettingsGeneralTab />)

    await screen.findByRole('button', { name: /save bridge/i })
    fireEvent.click(screen.getByRole('button', { name: /create pairing code/i }))
    await screen.findByText('PAIRME')

    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    await waitFor(() => expect(server.allowedChatIds).toContain(PAIRED_CHAT_ID))
    // The field showed the pre-pairing list; it must be refreshed from the server answer, not left stale.
    const field = screen.getByRole('textbox', { name: 'Allowed chat IDs' })
    await waitFor(() => expect(field).toHaveValue(String(PAIRED_CHAT_ID)))
    fetchMock.mockRestore()
  })

  it('still saves chat IDs the user typed, so an untouched field cannot make the box read-only', async () => {
    const { fetchMock, server } = setupBridgeServer([111])
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    await waitFor(() => expect(server.allowedChatIds).toEqual([111, 222]))
    fetchMock.mockRestore()
  })

  it('tells the user in the pairing message how the chat ID reaches this form', async () => {
    const { fetchMock } = setupBridgeServer([])
    render(<SettingsGeneralTab />)

    await screen.findByRole('button', { name: /save bridge/i })
    fireEvent.click(screen.getByRole('button', { name: /create pairing code/i }))
    // /pairing code/i is ambiguous (the hint above and the Create button both contain it), so anchor on the notice.
    const notice = await screen.findByText(/expires at/i)
    expect(notice).toHaveTextContent(/save bridge/i)
    fetchMock.mockRestore()
  })

  it('does not send the stale typed list again when a failed save is retried after a pairing', async () => {
    const { fetchMock, server } = setupBridgeServer([111])
    render(<SettingsGeneralTab />)

    // A value that differs from the loaded one, otherwise React fires no change and the field never counts as edited.
    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })

    // The first save fails: nothing reaches the server, and the pairing lands on a later request instead.
    server.failNextPut = true
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))
    await screen.findByRole('alert')

    // A failed save means the typed list is stale, so the form reloads the server answer (#972).
    await waitFor(() => expect(field).toHaveValue('111'))

    fireEvent.click(screen.getByRole('button', { name: /create pairing code/i }))
    await screen.findByText('PAIRME')

    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    // The retry must not resend the pre-pairing list: server truth wins unless the user types again (#966).
    await waitFor(() => expect(server.allowedChatIds).toEqual([111, PAIRED_CHAT_ID]))
    await waitFor(() => expect(field).toHaveValue('111, 424242'))
    fetchMock.mockRestore()
  })

  it('documents the last-write-wins limit: an edited field still overwrites a chat paired afterwards', async () => {
    const { fetchMock, server } = setupBridgeServer([])
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '999' } })
    fireEvent.click(screen.getByRole('button', { name: /create pairing code/i }))
    await screen.findByText('PAIRME')

    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    // Known and accepted in #966: the edit happened before the pairing, so the typed list is sent and wins.
    await waitFor(() => expect(server.allowedChatIds).toEqual([999]))
    fetchMock.mockRestore()
  })

  it('sends an explicit empty list when the user clears the field, denying every chat', async () => {
    const { fetchMock, server } = setupBridgeServer([111])
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    await waitFor(() => expect(field).toHaveValue('111'))
    fireEvent.change(field, { target: { value: '' } })

    fireEvent.click(screen.getByRole('button', { name: 'Save bridge' }))

    // Clearing is an edit, so [] goes on the wire: an explicit deny-all, never the "preserve" signal (#966, fail-closed).
    await waitFor(() => expect(server.allowedChatIds).toEqual([]))
    fetchMock.mockRestore()
  })
})

// Issue 977: an edited chat-ID list is sent with the tag of the list it was edited from, so a chat that paired after
// the form loaded turns the save into a 409 instead of a silent deletion. The mock enforces the server's contract
// (ChatBridgeEndpoints.cs): the tag is checked only when a list is present, and a mismatch writes nothing.
describe('Telegram chat-ID save conflicts (issue 977)', () => {
  const PAIRED_CHAT_ID = 424242
  const CONFLICT_MESSAGE = 'A chat paired since this form was loaded, so the chat-ID list was not overwritten. Reload the list and apply your change again.'
  const tagOf = (ids: number[]) => [...ids].sort((a, b) => a - b).join(',')

  function setupTaggedBridgeServer(options: { withTag?: boolean } = {}) {
    const withTag = options.withTag ?? true
    const server = { allowedChatIds: [111], conflicts: 0, puts: 0 }
    const body = () => ({
      enabled: true,
      writeEnabled: false,
      tokenConfigured: true,
      secretUnreadable: false,
      boundRoomId: null,
      allowedChatIds: server.allowedChatIds,
      allowedRoomIds: [],
      pairingCodeActive: false,
      ...(withTag ? { allowedChatIdsTag: tagOf(server.allowedChatIds) } : {}),
    })
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.endsWith('/api/rooms')) return jsonAnswer(200, [])
      if (url.endsWith('/api/app-settings')) {
        const appBody = init?.method === 'PUT' ? String(init.body) : '{"keepAwakeEnabled":false,"automationEnabled":false}'
        return jsonAnswer(200, JSON.parse(appBody))
      }
      if (url.endsWith('/api/chat-bridge/telegram')) {
        if (init?.method === 'PUT') {
          server.puts += 1
          const sent = JSON.parse(String(init.body)) as { allowedChatIds?: number[]; allowedChatIdsTag?: string }
          if (withTag && sent.allowedChatIds !== undefined && sent.allowedChatIdsTag !== tagOf(server.allowedChatIds)) {
            server.conflicts += 1
            return jsonAnswer(409, { error: CONFLICT_MESSAGE })
          }
          if (sent.allowedChatIds !== undefined) server.allowedChatIds = sent.allowedChatIds
        }
        return jsonAnswer(200, body())
      }
      return jsonAnswer(200, {})
    })
    // The chat replies `/pair CODE`: the server appends it between this client's requests.
    const pairNow = () => { server.allowedChatIds = [...server.allowedChatIds, PAIRED_CHAT_ID] }
    return { fetchMock, server, pairNow }
  }

  it('refuses to overwrite a chat that paired after the form loaded and refreshes the list', async () => {
    const { fetchMock, server, pairNow } = setupTaggedBridgeServer()
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })
    pairNow()
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    // The server's own reason must reach the user, not the generic save-failure wording.
    expect(await screen.findByRole('alert')).toHaveTextContent(/paired since this form was loaded/i)
    await waitFor(() => expect(field).toHaveValue(`111, ${PAIRED_CHAT_ID}`))
    expect(server.allowedChatIds).toEqual([111, PAIRED_CHAT_ID])
    expect(server.conflicts).toBe(1)
    fetchMock.mockRestore()
  })

  it('applies the change on the next save, because the reload carried a fresh tag', async () => {
    const { fetchMock, server, pairNow } = setupTaggedBridgeServer()
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })
    pairNow()
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))
    await waitFor(() => expect(field).toHaveValue(`111, ${PAIRED_CHAT_ID}`))

    fireEvent.change(field, { target: { value: '111, 222, 424242' } })
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    await waitFor(() => expect(server.allowedChatIds).toEqual([111, 222, PAIRED_CHAT_ID]))
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    expect(server.conflicts).toBe(1)
    fetchMock.mockRestore()
  })

  it('keeps a bridge save that failed for another reason on the generic message', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT') {
        return jsonAnswer(500, { error: 'The settings store is still starting up.' })
      }
      return answerOtherEndpoints(url, init)
    })
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '123456789' } })
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/failed to save the telegram bridge setting/i)
    fetchMock.mockRestore()
  })

  // Critic finding 3 on #978: the reload replaces the field with the server's list, so without surfacing the typed
  // value the admin's intended addition was lost with only an error to explain it.
  it('shows the discarded list after a conflict and clears it once the field is edited again', async () => {
    const { fetchMock, pairNow } = setupTaggedBridgeServer()
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })
    pairNow()
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/paired since this form was loaded/i)
    const draft = await screen.findByRole('status')
    expect(draft).toHaveTextContent('111, 222')
    // The field itself must point at the notice, so a screen reader hears it with the input, not as a stray node.
    const describedBy = field.getAttribute('aria-describedby')
    expect(describedBy).toBeTruthy()
    expect(document.getElementById((describedBy as string).split(' ')[1])).toHaveTextContent(/was not saved/i)

    // Typing again replaces the discarded draft, so the notice must not linger above a different list.
    fireEvent.change(field, { target: { value: '111, 222, 333' } })
    await waitFor(() => expect(screen.queryByRole('status')).toBeNull())
    fetchMock.mockRestore()
  })

  it('drops the discarded list once a save succeeds', async () => {
    const { fetchMock, server, pairNow } = setupTaggedBridgeServer()
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })
    pairNow()
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))
    await screen.findByRole('status')

    fireEvent.change(field, { target: { value: '111, 222, 424242' } })
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    await waitFor(() => expect(server.allowedChatIds).toEqual([111, 222, PAIRED_CHAT_ID]))
    await waitFor(() => expect(screen.queryByRole('status')).toBeNull())
    fetchMock.mockRestore()
  })

  // An older server sends no tag; the client then sends none, and the save must stay unconditional rather than
  // failing - the same compatibility rule the backend tests pin.
  it('saves unconditionally when the server sent no tag', async () => {
    const { fetchMock, server } = setupTaggedBridgeServer({ withTag: false })
    render(<SettingsGeneralTab />)

    const field = await screen.findByRole('textbox', { name: 'Allowed chat IDs' })
    fireEvent.change(field, { target: { value: '111, 222' } })
    fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

    await waitFor(() => expect(server.allowedChatIds).toEqual([111, 222]))
    expect(server.conflicts).toBe(0)
    await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
    fetchMock.mockRestore()
  })
})
