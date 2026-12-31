import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { ChatPage } from './ChatPage'
import { ConfirmProvider } from '../components/ui/ConfirmDialog/ConfirmDialog'
import { MESSAGE_PAGE_SIZE } from '../hooks/useRoomChat'
import { TRANSCRIPT_MOUNTED_PAGE_LIMIT } from '../transcriptWindow'
import type { PendingApprovalResponse } from '../types/api'

const ROOM_ID = '11111111-1111-1111-1111-111111111111'
const BOT_RESEARCHER_ID = '22222222-2222-2222-2222-222222222222'
const BOT_CRITIC_ID = '33333333-3333-3333-3333-333333333333'
const APPROVAL_ID = '44444444-4444-4444-4444-444444444444'
const ROOM_OPS_ID = '55555555-5555-5555-5555-555555555555'

const seededBots = [
  {
    id: BOT_RESEARCHER_ID,
    name: 'Researcher',
    roleDescription: 'Investigates topics and gathers evidence.',
    systemPrompt: 'You are Researcher.',
    isEnabled: true,
    avatarIcon: 'Search',
    avatarColor: '#6366f1',
    llmEndpointId: null,
    baseUrlOverride: null,
    hasApiKeyOverride: false,
    modelIdOverride: null,
    approvalPolicy: 'CriticalOnly',
    pluginBindingsJson: '[]',
    mcpServerIdsJson: '[]',
    createdAt: '2026-11-27T10:00:00Z',
  },
  {
    id: BOT_CRITIC_ID,
    name: 'Critic',
    roleDescription: 'Challenges assumptions and spots risks.',
    systemPrompt: 'You are Critic.',
    isEnabled: true,
    avatarIcon: 'ShieldAlert',
    avatarColor: '#f59e0b',
    llmEndpointId: null,
    baseUrlOverride: null,
    hasApiKeyOverride: false,
    modelIdOverride: null,
    approvalPolicy: 'CriticalOnly',
    pluginBindingsJson: '[]',
    mcpServerIdsJson: '[]',
    createdAt: '2026-11-27T10:01:00Z',
  },
]

const seededRooms = [
  {
    id: ROOM_ID,
    name: '#generale',
    maxConsecutiveTurns: 6,
    turboModeEnabled: false,
    createdAt: '2026-11-27T10:00:00Z',
    bots: [
      {
        id: BOT_RESEARCHER_ID,
        name: 'Researcher',
        roleDescription: 'Investigates topics and gathers evidence.',
        avatarIcon: 'Search',
        avatarColor: '#6366f1',
        isEnabled: true,
        displayOrder: 0,
      },
      {
        id: BOT_CRITIC_ID,
        name: 'Critic',
        roleDescription: 'Challenges assumptions and spots risks.',
        avatarIcon: 'ShieldAlert',
        avatarColor: '#f59e0b',
        isEnabled: true,
        displayOrder: 1,
      },
    ],
  },
]

const seededMessages = [
  {
    id: 'aaaa1111-1111-1111-1111-111111111111',
    chatRoomId: ROOM_ID,
    role: 'user',
    botDefinitionId: null,
    senderName: 'User',
    content: 'Hello team, please review our release plan.',
    createdAt: '2026-11-27T10:05:00Z',
  },
  {
    id: 'aaaa2222-2222-2222-2222-222222222222',
    chatRoomId: ROOM_ID,
    role: 'assistant',
    botDefinitionId: BOT_RESEARCHER_ID,
    senderName: 'Researcher',
    content: 'I checked the checklist and all prerequisites are ready.',
    createdAt: '2026-11-27T10:05:10Z',
  },
]

const seededApprovals = [
  {
    id: APPROVAL_ID,
    chatRoomId: ROOM_ID,
    botDefinitionId: BOT_CRITIC_ID,
    botName: 'Critic',
    title: 'Deploy to production cluster',
    rationale: 'Database migration must run before traffic switch.',
    impact: 'Brief 5-second downtime during migration.',
    status: 'Pending',
    comment: null,
    createdAt: '2026-11-27T10:06:00Z',
    resolvedAt: null,
  },
]

function jsonResponse(data: unknown, status = 200) {
  return new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function sseResponse(events: unknown[]) {
  const encoder = new TextEncoder()
  const payload = events.map((e) => `data: ${JSON.stringify(e)}\n\n`).join('')
  const stream = new ReadableStream({
    start(controller) {
      controller.enqueue(encoder.encode(payload))
      controller.close()
    },
  })
  return new Response(stream, {
    status: 200,
    headers: { 'Content-Type': 'text/event-stream' },
  })
}

function setupDefaultFetchMock(overrides?: {
  approvals?: typeof seededApprovals
  messages?: typeof seededMessages | (() => unknown[])
  onResolve?: (url: string, init?: RequestInit) => void
  onChat?: (url: string, init?: RequestInit) => Response
  onStop?: (url: string, init?: RequestInit) => void
  rooms?: unknown[]
  /** Answer for GET /api/endpoints read by the first-run guide; unset means the request fails. */
  endpoints?: unknown[]
  otherRoomHistoryPending?: Promise<void>
  otherRoomMessages?: unknown[]
  /** Server-side run status for the active room; a function is consulted on every poll. */
  runStatus?: unknown | (() => unknown)
  /** Answers the status endpoint from the nth call (1-based), e.g. to fail the probe that opens the room (#570). */
  onStatus?: (callIndex: number) => Response
  /** Value of the app-wide automation master switch read by the header pill (#615). */
  automationEnabled?: boolean
  /** Configuration keys the install reports as administrator-managed (#918); empty means nothing is locked. */
  lockedKeys?: string[]
  /**
   * Answers the erasure request behind a room delete or a history delete, per room id (#1076). Unset keeps
   * the silent answer - nothing survived - so only tests that care about a kept copy see a warning.
   */
  onErase?: (roomId: string) => { backupCopiesKept: number }
  /** Holds the erasure request open so a test can answer it after the dialog is gone (#1076). */
  erasePending?: Promise<void>
  /** Replaces the whole app-settings answer, e.g. to hold the managed-settings read pending or fail it (#918). */
  appSettings?: () => Response | Promise<Response>
}) {
  let statusCalls = 0
  const resolveRunStatus = () =>
    typeof overrides?.runStatus === 'function' ? overrides.runStatus() : (overrides?.runStatus ?? { isRunning: false })
  const resolveMessages = () =>
    typeof overrides?.messages === 'function' ? overrides.messages() : (overrides?.messages ?? seededMessages)
  let currentApprovals: PendingApprovalResponse[] = (overrides?.approvals ?? seededApprovals).map((a) => ({ ...a }))
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = typeof input === 'string' ? input : input.toString()
    const method = (init?.method ?? 'GET').toUpperCase()

    if (url.endsWith('/api/rooms') && method === 'GET') {
      return jsonResponse(overrides?.rooms ?? seededRooms)
    }
    if (url.endsWith('/api/endpoints') && method === 'GET' && overrides?.endpoints) {
      return jsonResponse(overrides.endpoints)
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/turbo-mode`) && method === 'PUT') {
      const body = JSON.parse(String(init?.body)) as { enabled: boolean }
      return jsonResponse({ ...seededRooms[0], turboModeEnabled: body.enabled })
    }
    if (url.includes('/api/audit') && method === 'GET') {
      return jsonResponse([])
    }
    if (url.endsWith('/api/bots') && method === 'GET') {
      return jsonResponse(seededBots)
    }
    // The header automation pill reads the app-wide master switch (#615); it renders nothing while
    // enabled, so the default mock answers it instead of falling through to the 404 below.
    if (url.endsWith('/api/app-settings') && method === 'GET') {
      if (overrides?.appSettings) return overrides.appSettings()
      return jsonResponse({
        keepAwakeEnabled: false,
        automationEnabled: overrides?.automationEnabled ?? true,
        lockedKeys: overrides?.lockedKeys ?? [],
      })
    }
    // The header indicator also reads this room's own automation (#576); it renders nothing while both
    // jobs are off, so the default mock answers it instead of falling through to the 404 below.
    if (url.match(/\/api\/rooms\/[^/?]+\/automation(\?|$)/) && method === 'GET') {
      return jsonResponse({ heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0 })
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/messages`) && method === 'GET') {
      return jsonResponse(resolveMessages())
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/approvals`) && method === 'GET') {
      return jsonResponse(currentApprovals)
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/status`) && method === 'GET') {
      statusCalls += 1
      return overrides?.onStatus ? overrides.onStatus(statusCalls) : jsonResponse(resolveRunStatus())
    }
    if (url.includes(`/api/approvals/${APPROVAL_ID}/resolve`) && method === 'POST') {
      overrides?.onResolve?.(url, init)
      const body = init?.body
        ? (JSON.parse(String(init.body)) as { approved: boolean; comment: string | null })
        : { approved: true, comment: null }
      currentApprovals = currentApprovals.map((a) =>
        a.id === APPROVAL_ID
          ? {
              ...a,
              status: body.approved ? 'Approved' : 'Rejected',
              comment: body.comment,
              resolvedAt: '2026-11-27T10:06:30Z',
            }
          : a,
      )
      return jsonResponse({
        approvalId: APPROVAL_ID,
        approved: body.approved,
        resolved: true,
      })
    }
    // Any other room (e.g. after a room switch) answers with its own history instead of 404; its message
    // fetch can be held pending so the switch is observed while the previous room's list is still loaded.
    const otherRoomGet = url.match(/\/api\/rooms\/([^/?]+)\/(messages|approvals|status)(\?|$)/)
    if (otherRoomGet && method === 'GET') {
      if (otherRoomGet[1] !== ROOM_ID && otherRoomGet[2] === 'messages') {
        await overrides?.otherRoomHistoryPending
        return jsonResponse(overrides?.otherRoomMessages ?? [])
      }
      return jsonResponse(otherRoomGet[2] === 'status' ? resolveRunStatus() : [])
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/chat`) && method === 'POST') {
      if (overrides?.onChat) {
        return overrides.onChat(url, init)
      }
      return sseResponse([
        { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-1', timestamp: '2026-11-27T10:07:00Z' },
        {
          type: 'TEXT_MESSAGE_START',
          messageId: 'msg-stream-1',
          role: 'assistant',
          botId: BOT_RESEARCHER_ID,
          botName: 'Researcher',
          avatarIcon: 'Search',
          avatarColor: '#6366f1',
          timestamp: '2026-11-27T10:07:01Z',
        },
        {
          type: 'TEXT_MESSAGE_CONTENT',
          messageId: 'msg-stream-1',
          delta: 'Streamed reply from Researcher.',
          timestamp: '2026-11-27T10:07:02Z',
        },
        {
          type: 'TEXT_MESSAGE_END',
          messageId: 'msg-stream-1',
          botId: BOT_RESEARCHER_ID,
          botName: 'Researcher',
          timestamp: '2026-11-27T10:07:03Z',
        },
        {
          type: 'RUN_FINISHED',
          threadId: ROOM_ID,
          runId: 'run-1',
          reason: 'Completed',
          turnsCompleted: 1,
          timestamp: '2026-11-27T10:07:04Z',
        },
      ])
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/stop`) && method === 'POST') {
      overrides?.onStop?.(url, init)
      return jsonResponse({ cancelled: true })
    }
    // DELETE for a room or its history: the body is the surviving-copy count (#1071), so a test can
    // make one action keep a copy and the next one erase everything (#1076).
    const erasure = url.match(/\/api\/rooms\/([^/?]+)(\/messages)?$/)
    if (erasure && method === 'DELETE') {
      await overrides?.erasePending
      return jsonResponse(overrides?.onErase?.(erasure[1]) ?? { backupCopiesKept: 0 })
    }

    return jsonResponse({ error: `Unhandled mock request: ${method} ${url}` }, 404)
  })
}

function renderChatPage(initialEntry = '/') {
  return render(
    <ConfirmProvider>
      <MemoryRouter initialEntries={[initialEntry]}>
        <ChatPage />
      </MemoryRouter>
    </ConfirmProvider>,
  )
}

/** Answers the in-app confirm dialog (#700) by clicking the named button, then waits for it to close. */
async function answerConfirm(button: string) {
  const dialog = await screen.findByRole('alertdialog')
  fireEvent.click(within(dialog).getByRole('button', { name: button }))
  await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
}

/**
 * Finds the Turbo toggle and waits until it is actionable. While the managed-settings read is still in flight the
 * control is deliberately inert (#918), so a test that exercises the unlocked path must not click before the
 * install's answer has landed - otherwise it would assert the pending state by accident.
 */
async function findTurboToggle(name: string) {
  const toggle = await screen.findByRole('button', { name })
  await waitFor(() => expect(toggle).toBeEnabled())
  return toggle
}

describe('ChatPage', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('shows the active room rules in a collapsible panel', async () => {
    setupDefaultFetchMock({ approvals: [], rooms: [{ ...seededRooms[0], rules: 'Answer in Italian.\nAsk before deploying.' }] })
    renderChatPage()

    const toggle = await screen.findByText('Room rules')
    const panel = toggle.closest('details')
    expect(panel).not.toBeNull()
    expect(panel).not.toHaveAttribute('open')
    fireEvent.click(toggle)
    expect(panel).toHaveAttribute('open')
    expect(screen.getByText(/Ask before deploying\./)).toBeInTheDocument()
  })

  it('opens the room named by ?room= (desktop notification links)', async () => {
    const otherRoom = { ...seededRooms[0], id: 'room-ops', name: '#ops', rules: 'Ops rules only.' }
    setupDefaultFetchMock({ approvals: [], rooms: [seededRooms[0], otherRoom] })
    renderChatPage('/?room=room-ops')

    expect(await screen.findByText('Room rules')).toBeInTheDocument()
    expect(screen.getByText(/Ops rules only\./)).toBeInTheDocument()
  })

  it('shows no rules panel when the room has no rules', async () => {
    setupDefaultFetchMock({ approvals: [], rooms: [{ ...seededRooms[0], rules: '   ' }] })
    renderChatPage()

    expect(await screen.findByRole('button', { name: /^#generale/i })).toBeInTheDocument()
    expect(screen.queryByText('Room rules')).not.toBeInTheDocument()
  })

  it('renders seeded rooms and persisted messages', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    expect(await screen.findByRole('button', { name: /^#generale/i })).toBeInTheDocument()
    expect(await screen.findByText('Hello team, please review our release plan.')).toBeInTheDocument()
    expect(await screen.findByText('I checked the checklist and all prerequisites are ready.')).toBeInTheDocument()
  })

  it('names the browser tab after the active room', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    await waitFor(() => expect(document.title).toBe('#generale · Asterly'))
  })

  it('toggles Turbo Mode and persists the room preference', async () => {
    const fetchMock = setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    fireEvent.click(await findTurboToggle('Turbo OFF'))
    await answerConfirm('Turn on Turbo Mode')

    expect(await screen.findByRole('button', { name: 'Turbo ON' })).toHaveAttribute('aria-pressed', 'true')
    expect(fetchMock).toHaveBeenCalledWith(
      `/api/rooms/${ROOM_ID}/turbo-mode`,
      expect.objectContaining({
        method: 'PUT',
        body: JSON.stringify({ enabled: true }),
      }),
    )
  })

  it('shows a banner above the composer while Turbo Mode is on and turns it off from there (issue 415)', async () => {
    const fetchMock = setupDefaultFetchMock({ approvals: [] })
    renderChatPage()
    expect(screen.queryByRole('region', { name: 'Turbo Mode is on' })).not.toBeInTheDocument()

    fireEvent.click(await findTurboToggle('Turbo OFF'))
    await answerConfirm('Turn on Turbo Mode')

    const banner = await screen.findByRole('region', { name: 'Turbo Mode is on' })
    expect(banner).toHaveTextContent('Turbo Mode: tools run without approval')
    fireEvent.click(within(banner).getByRole('button', { name: 'Turn off' }))
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Turbo Mode is on' })).not.toBeInTheDocument())
    expect(fetchMock).toHaveBeenCalledWith(
      `/api/rooms/${ROOM_ID}/turbo-mode`,
      expect.objectContaining({ body: JSON.stringify({ enabled: false }) }),
    )
  })

  it('lists the room bots in the empty state and inserts the mention into the focused composer (issue 418)', async () => {
    // An empty room: with the default seeded messages the empty state only shows until the history arrives (issue 488).
    setupDefaultFetchMock({ approvals: [], messages: [] })
    renderChatPage()

    const group = await screen.findByRole('group', { name: 'Bots in this room' })
    const researcher = within(group).getByRole('button', { name: /Researcher/ })
    expect(researcher).toHaveTextContent('Investigates topics and gathers evidence.')
    fireEvent.click(researcher)

    await waitFor(() => expect(screen.getByPlaceholderText(/message #generale/i)).toHaveValue('@Researcher '))
    await waitFor(() => expect(screen.getByPlaceholderText(/message #generale/i)).toHaveFocus())
  })

  it('announces the message match count and connects the filter to the conversation', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const filter = await screen.findByRole('searchbox', { name: 'Filter messages' })
    expect(filter).toHaveAttribute('aria-controls', 'conversation')
    fireEvent.change(filter, { target: { value: 'release' } })

    expect(await screen.findByRole('status', { name: 'Message filter results' })).toHaveTextContent('1 matching message')
    expect(screen.getByText('Hello team, please review our release plan.')).toBeInTheDocument()
    expect(screen.queryByText('I checked the checklist and all prerequisites are ready.')).not.toBeInTheDocument()
  })

  it('shows a clearable no-matches state naming the filter term', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    fireEvent.change(await screen.findByRole('searchbox', { name: 'Filter messages' }), {
      target: { value: 'unicorn' },
    })

    expect(await screen.findByRole('status', { name: 'Message filter results' })).toHaveTextContent('0 matching messages')
    expect(screen.getByText('No messages match "unicorn".')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Clear filter' }))

    expect(await screen.findByText('Hello team, please review our release plan.')).toBeInTheDocument()
    expect(screen.queryByText('No messages match "unicorn".')).not.toBeInTheDocument()
  })

  const unconfiguredEndpoint = [{
    id: 'e1', name: 'freellmapi', provider: 'OpenAiCompatible', baseUrl: 'http://localhost:8000/v1',
    hasApiKey: false, modelId: 'default', apiVersion: null, isDefault: true, createdAt: '2026-11-27T10:00:00Z',
  }]

  it('shows the setup guide in an empty room while no LLM endpoint is configured', async () => {
    setupDefaultFetchMock({ approvals: [], messages: [], endpoints: unconfiguredEndpoint })
    renderChatPage()

    expect(await screen.findByRole('heading', { name: /set up asterly/i })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /add an llm endpoint/i })).toHaveAttribute('href', '/settings?tab=endpoints')
  })

  it('hides the setup guide when the room has messages or the endpoint lookup fails', async () => {
    setupDefaultFetchMock({ endpoints: unconfiguredEndpoint })
    const { unmount } = renderChatPage()
    expect(await screen.findByText('Hello team, please review our release plan.')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: /set up asterly/i })).not.toBeInTheDocument()
    unmount()

    setupDefaultFetchMock({ approvals: [], messages: [] })
    renderChatPage()
    expect(await screen.findByText('Start a conversation or @mention a bot to begin.')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: /set up asterly/i })).not.toBeInTheDocument()
  })

  it('keeps the start-conversation empty state when filtering a room with no messages', async () => {
    setupDefaultFetchMock({ approvals: [], messages: [] })
    renderChatPage()

    fireEvent.change(await screen.findByRole('searchbox', { name: 'Filter messages' }), {
      target: { value: 'unicorn' },
    })

    expect(await screen.findByText('Start a conversation or @mention a bot to begin.')).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Message filter results' })).toHaveTextContent('0 matching messages')
    expect(screen.queryByText('No messages match "unicorn".')).not.toBeInTheDocument()
  })

  it('opens a keyboard shortcuts dialog from the footer button and with ? outside text fields (issue 419)', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    fireEvent.click(await screen.findByRole('button', { name: 'Keyboard shortcuts' }))
    const dialog = await screen.findByRole('dialog', { name: 'Keyboard shortcuts' })
    for (const text of ['Send the message', 'New line', 'Queue the message for later', 'Turn Turbo Mode on or off', 'Quick open a wiki page (Wiki)', 'Close the mention list', 'Move between Settings sections']) {
      expect(within(dialog).getByText(text)).toBeInTheDocument()
    }
    fireEvent.keyDown(dialog, { key: 'Escape' })
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Keyboard shortcuts' })).not.toBeInTheDocument())

    const input = screen.getByPlaceholderText(/message #generale/i)
    fireEvent.keyDown(input, { key: '?' })
    expect(screen.queryByRole('dialog', { name: 'Keyboard shortcuts' })).not.toBeInTheDocument()
    fireEvent.keyDown(document.body, { key: '?' })
    expect(await screen.findByRole('dialog', { name: 'Keyboard shortcuts' })).toBeInTheDocument()
  })

  it('exposes the shortcuts of the Turbo and Queue controls with aria-keyshortcuts (issue 419)', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    expect(await screen.findByRole('button', { name: 'Turbo OFF' })).toHaveAttribute('aria-keyshortcuts', 'Control+Shift+T')
  })

  it('keeps the secondary header actions behind a More toggle on narrow screens (issue 410)', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const more = await screen.findByRole('button', { name: 'More' })
    expect(more).toHaveAttribute('aria-expanded', 'false')
    expect(document.getElementById('chat-more-actions')).toHaveClass('hidden')
    fireEvent.click(more)
    expect(more).toHaveAttribute('aria-expanded', 'true')
    expect(document.getElementById('chat-more-actions')).toHaveClass('flex')
    expect(screen.getByRole('main', { name: 'Conversation' })).toHaveAttribute('tabindex', '0')
  })

  // Visually hidden text (sr-only) is position:absolute. With no positioned ancestor its containing block is the
  // document, so it escapes the scrolling message list and, in a long history, makes the whole page scrollable
  // (87103px measured against a 987px window). The list must be the containing block. jsdom has no layout, so the
  // positioning class is what can be asserted here.
  it('makes the conversation list the containing block of its visually hidden text', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const conversation = await screen.findByRole('main', { name: 'Conversation' })
    expect(conversation).toHaveClass('relative')
    expect(conversation).toHaveClass('overflow-y-auto')
  })

  it('shows a stored run failure after a reload, with the reason and a Retry that resends the last message (issue 413)', async () => {
    let chats = 0
    setupDefaultFetchMock({
      approvals: [],
      messages: [
        seededMessages[0],
        {
          id: 'aaaa3333-3333-3333-3333-333333333333', chatRoomId: ROOM_ID, role: 'system', botDefinitionId: null,
          senderName: 'Asterly', content: "LLM endpoint 'default-llm' is unreachable (network error)", createdAt: '2026-11-27T10:06:00Z',
        },
      ],
      onChat: () => {
        chats += 1
        return sseResponse([{ type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-9', reason: 'ok', turnsCompleted: 1, timestamp: '2026-11-27T10:07:00Z' }])
      },
    })
    renderChatPage()

    const failure = await screen.findByRole('group', { name: 'Run failed' })
    expect(failure).toHaveTextContent('No reply')
    expect(failure).toHaveTextContent("LLM endpoint 'default-llm' is unreachable")
    fireEvent.click(within(failure).getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(chats).toBe(1))
  })

  it('renders Turbo Mode toggle with a single label and clear visible on/off state text', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const toggleOff = await findTurboToggle('Turbo OFF')
    expect(toggleOff).toHaveAttribute('aria-pressed', 'false')
    expect(toggleOff.textContent).toMatch(/\b(OFF|Off)\b/)
    expect(toggleOff.textContent).not.toMatch(/Turbo.*Turbo/i)

    fireEvent.click(toggleOff)
    await answerConfirm('Turn on Turbo Mode')

    const toggleOn = await screen.findByRole('button', { name: 'Turbo ON' })
    expect(toggleOn).toHaveAttribute('aria-pressed', 'true')
    expect(toggleOn.textContent).toMatch(/\b(ON|On)\b/)
    expect(toggleOn.textContent).not.toMatch(/Turbo.*Turbo/i)
  })

  it('names the Turbo toggle with its visible text and describes what it does', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const toggle = await screen.findByRole('button', { name: 'Turbo OFF' })

    // WCAG 2.5.3: the accessible name is the visible label, not a longer sentence that merely mentions it.
    expect(toggle).not.toHaveAttribute('aria-label')
    expect(toggle).toHaveAccessibleDescription(/runs every tool call without approval/i)
  })

  it('warns that Clear deletes messages, pending approvals and room memory permanently, and does nothing when declined', async () => {
    const fetchMock = setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const clear = await screen.findByRole('button', { name: /^clear$/i })
    await waitFor(() => expect(clear).toBeEnabled())
    fireEvent.click(clear)

    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveAccessibleName(/Delete the history of/i)
    expect(within(dialog).getByText(/cannot be undone/i)).toBeInTheDocument()
    expect(within(dialog).getByText('All its messages')).toBeInTheDocument()
    expect(within(dialog).getByText('Its pending approvals')).toBeInTheDocument()
    expect(within(dialog).getByText(/room memory/i)).toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('/messages'), expect.objectContaining({ method: 'DELETE' }))
  })

  // Issue 1076 AC1: a room action that erased everything must take #1071's warning line back down.
  // runRoomAction only writes `if (notice)`, so a silent success used to leave whatever the previous
  // action had shown - here, the amber warning of the delete before it.
  it('removes an earlier backup warning when the next room action erases everything', async () => {
    let kept = 1
    setupDefaultFetchMock({ approvals: [], onErase: () => ({ backupCopiesKept: kept }) })
    renderChatPage()

    const clear = await screen.findByRole('button', { name: /^clear$/i })
    await waitFor(() => expect(clear).toBeEnabled())
    fireEvent.click(clear)
    await answerConfirm('Delete history')

    const warning = await screen.findByText(
      '1 backup copy could not be deleted. What you deleted is still readable in it.',
    )
    // AC3's mechanism, same surface: the warning arrives inside a live region that was already there.
    const region = screen.getByRole('status', { name: 'Room action results' })
    expect(region).toHaveTextContent(warning.textContent ?? '')

    // Clear is disabled in an empty room, so the transcript needs one message back before the second
    // action can be taken; the reply is streamed by the default mock.
    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'Anything new?' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    await screen.findByText('Streamed reply from Researcher.')

    kept = 0
    const clearAgain = screen.getByRole('button', { name: /^clear$/i })
    await waitFor(() => expect(clearAgain).toBeEnabled())
    fireEvent.click(clearAgain)
    await answerConfirm('Delete history')

    await waitFor(() => expect(region).toBeEmptyDOMElement())
    expect(screen.queryByText(/backup cop(y|ies) could not be deleted/)).not.toBeInTheDocument()
  })

  // Issue 1076 AC2: the warning names no room, and nothing reset it on a room change, so it could be
  // read against the room that was switched to - the one it was never about.
  it('drops the backup warning when the user switches rooms', async () => {
    setupDefaultFetchMock({
      approvals: [],
      rooms: [seededRooms[0], { ...seededRooms[0], id: ROOM_OPS_ID, name: '#ops' }],
      otherRoomMessages: [{ ...seededMessages[0], id: 'ops-msg-1', chatRoomId: ROOM_OPS_ID, content: 'Ops room history message.' }],
      onErase: () => ({ backupCopiesKept: 1 }),
    })
    renderChatPage()

    const clear = await screen.findByRole('button', { name: /^clear$/i })
    await waitFor(() => expect(clear).toBeEnabled())
    fireEvent.click(clear)
    await answerConfirm('Delete history')
    expect(await screen.findByText(/backup copy could not be deleted/)).toBeInTheDocument()

    fireEvent.click(await screen.findByRole('button', { name: /^#ops/i }))
    expect(await screen.findByText('Ops room history message.')).toBeInTheDocument()

    expect(screen.getByRole('status', { name: 'Room action results' })).toBeEmptyDOMElement()
    expect(screen.queryByText(/backup cop(y|ies) could not be deleted/)).not.toBeInTheDocument()
  })

  // Issue 1076 (supervisor's defect 1): ConfirmDialog resolves confirm() as soon as the user closes it
  // while the request is still in flight (ConfirmDialog.tsx cancel()), so the code after `await confirm`
  // read a notice that was still null and the warning was never shown at all.
  it('shows the backup warning when the dialog is closed before the request answers', async () => {
    let releaseErase = () => {}
    setupDefaultFetchMock({
      approvals: [],
      erasePending: new Promise<void>((resolve) => { releaseErase = resolve }),
      onErase: () => ({ backupCopiesKept: 1 }),
    })
    renderChatPage()

    const clear = await screen.findByRole('button', { name: /^clear$/i })
    await waitFor(() => expect(clear).toBeEnabled())
    fireEvent.click(clear)
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete history' }))
    // The dialog offers Close, not Cancel, once the action is running; clicking it settles the confirm.
    fireEvent.click(await screen.findByRole('button', { name: 'Close' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    releaseErase()
    const warning = await screen.findByText(
      '1 backup copy could not be deleted. What you deleted is still readable in it.',
    )
    expect(screen.getByRole('status', { name: 'Room action results' })).toHaveTextContent(
      warning.textContent ?? '',
    )
  })

  // Issue 1076 AC2, as corrected: deleting the room that is open switches activeRoomId in the same step
  // that sets the warning, so a reset driven by an effect on activeRoomId would wipe #1071's warning on
  // the most common path. The clearing belongs to the user's selection, not to the id changing.
  it('keeps the backup warning when the room on screen is the one deleted', async () => {
    setupDefaultFetchMock({
      approvals: [],
      rooms: [seededRooms[0], { ...seededRooms[0], id: ROOM_OPS_ID, name: '#ops' }],
      otherRoomMessages: [{ ...seededMessages[0], id: 'ops-msg-1', chatRoomId: ROOM_OPS_ID, content: 'Ops room history message.' }],
      onErase: () => ({ backupCopiesKept: 1 }),
    })
    renderChatPage()

    const clear = await screen.findByRole('button', { name: /^clear$/i })
    await waitFor(() => expect(clear).toBeEnabled())
    fireEvent.click(clear)
    await answerConfirm('Delete history')
    const warning = await screen.findByText(/backup copy could not be deleted/)

    // Deleting #generale, which is the active room: the fallback becomes active in the same step.
    fireEvent.click(await screen.findByRole('button', { name: 'Room actions for #generale' }))
    fireEvent.click(await screen.findByRole('button', { name: 'Delete room' }))
    await answerConfirm('Delete room')

    await waitFor(() => expect(screen.getByText('Ops room history message.')).toBeInTheDocument())
    expect(warning).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Room action results' })).toHaveTextContent(
      warning.textContent ?? '',
    )
  })

  it('lets the composer row wrap on a narrow screen so the message field never collapses (issue 395)', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const field = await screen.findByRole('textbox', { name: 'Message' })
    // jsdom has no layout: pin the classes that give the field its own row below the sm breakpoint.
    expect(field.closest('form')).toHaveClass('flex-wrap')
    expect(field).toHaveClass('basis-full')
    const send = screen.getByRole('button', { name: /^send$/i })
    expect(send).toHaveClass('shrink-0', 'whitespace-nowrap')
  })

  it('asks for confirmation before enabling Turbo Mode and does nothing when it is declined', async () => {
    const fetchMock = setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    fireEvent.click(await findTurboToggle('Turbo OFF'))

    const dialog = await screen.findByRole('alertdialog')
    expect(within(dialog).getByText(/without approval/i)).toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('/turbo-mode'), expect.anything())
    expect(screen.getByRole('button', { name: 'Turbo OFF' })).toHaveAttribute('aria-pressed', 'false')
  })

  it('does not ask for confirmation when Turbo Mode is turned off, and announces the change', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    fireEvent.click(await findTurboToggle('Turbo OFF'))
    await answerConfirm('Turn on Turbo Mode')
    expect(await screen.findByRole('button', { name: 'Turbo ON' })).toBeInTheDocument()
    expect(await screen.findByText('Turbo Mode is on: tools run without approval.')).toHaveAttribute('role', 'status')

    fireEvent.click(screen.getByRole('button', { name: 'Turbo ON' }))

    expect(await screen.findByRole('button', { name: 'Turbo OFF' })).toBeInTheDocument()
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(await screen.findByText('Turbo Mode is off.')).toHaveAttribute('role', 'status')
  })

  it('ignores Ctrl+Shift+T while the user is typing in a text field', async () => {
    const fetchMock = setupDefaultFetchMock({ approvals: [] })
    renderChatPage()
    await screen.findByRole('button', { name: 'Turbo OFF' })
    const composer = screen.getByRole('textbox', { name: /message/i })

    composer.focus()
    composer.dispatchEvent(new KeyboardEvent('keydown', { key: 't', ctrlKey: true, shiftKey: true, bubbles: true }))
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50))
    })

    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('/turbo-mode'), expect.anything())
    expect(screen.getByRole('button', { name: 'Turbo OFF' })).toHaveAttribute('aria-pressed', 'false')
  })

  it('toggles Turbo Mode with Ctrl+Shift+T', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    // Press the shortcut as soon as the toggle renders (as a slow CI runner can), but only once it is actionable:
    // while the managed-settings read is still in flight the control is deliberately inert (#918).
    await new Promise<void>((resolve) => {
      const observer = new MutationObserver(() => {
        const toggle = screen.queryByRole('button', { name: 'Turbo OFF' })
        if (!toggle || (toggle as HTMLButtonElement).disabled) return
        observer.disconnect()
        fireEvent.keyDown(window, { key: 't', ctrlKey: true, shiftKey: true })
        resolve()
      })
      observer.observe(document.body, { childList: true, subtree: true, attributes: true })
    })

    await answerConfirm('Turn on Turbo Mode')
    expect(await screen.findByRole('button', { name: 'Turbo ON' })).toHaveAttribute('aria-pressed', 'true')
  })

  // Issue 918: an administrator-managed Turbo Mode must not be offered as an ordinary switch.
  describe('Turbo Mode under a managed-settings lock', () => {
    it('disables the toggle and shows a visible explanation when TurboMode:Allowed is managed', async () => {
      setupDefaultFetchMock({ approvals: [], lockedKeys: ['TurboMode:Allowed'] })
      renderChatPage()

      const toggle = await screen.findByRole('button', { name: 'Turbo OFF' })
      expect(toggle).toBeDisabled()
      // WCAG 2.5.3: disabling the control must not rename it.
      expect(toggle).toHaveAccessibleName('Turbo OFF')
      // The reason is text, not a tooltip: a keyboard user cannot hover the disabled control.
      const note = screen.getByText('Managed by your organization')
      expect(note).not.toHaveClass('sr-only')
      expect(note.closest('p')).not.toHaveClass('sr-only')
      expect(toggle).toHaveAccessibleDescription(/does not allow Turbo Mode/i)
    })

    it('leaves the toggle usable when the install locks nothing', async () => {
      const fetchMock = setupDefaultFetchMock({ approvals: [], lockedKeys: [] })
      renderChatPage()

      const toggle = await screen.findByRole('button', { name: 'Turbo OFF' })
      expect(toggle).toBeEnabled()
      expect(screen.queryByText('Managed by your organization')).not.toBeInTheDocument()

      fireEvent.click(toggle)
      await answerConfirm('Turn on Turbo Mode')
      expect(await screen.findByRole('button', { name: 'Turbo ON' })).toHaveAttribute('aria-pressed', 'true')
      expect(fetchMock).toHaveBeenCalledWith(
        `/api/rooms/${ROOM_ID}/turbo-mode`,
        expect.objectContaining({ method: 'PUT', body: JSON.stringify({ enabled: true }) }),
      )
    })

    // Issue 923: the warning strip used to render from the room flag alone, so a stored `turboModeEnabled: true` on a
    // locked install advertised unsupervised tool runs that TurboModePolicy never allows, with a Turn off the #918
    // gate refuses. The strip is still shown (the stale flag deserves to be visible) but says what is in effect.
    // #924 F1/F2: the toggle reports the *effective* state too, and Turn off now performs the write that clears it.
    it('shows the banner as organization-disabled, without a dead Turn off, when Turbo Mode is managed', async () => {
      const fetchMock = setupDefaultFetchMock({
        approvals: [],
        rooms: [{ ...seededRooms[0], turboModeEnabled: true }],
        lockedKeys: ['TurboMode:Allowed'],
      })
      renderChatPage()

      const banner = await screen.findByRole('region', { name: 'Turbo Mode is disabled' })
      expect(banner).toHaveTextContent(/disabled by your organization/i)
      expect(banner).not.toHaveTextContent(/without approval/i)
      // F1: nothing on the page may claim Turbo is running while the policy clamps it off (TurboModePolicy.Effective).
      expect(await screen.findByRole('button', { name: 'Turbo OFF' })).toHaveAttribute('aria-pressed', 'false')
      // Issue 926: the sidebar row says the same thing - no 'Turbo Mode is on' marker for a clamped room.
      expect(screen.queryByText('Turbo Mode is on')).not.toBeInTheDocument()
      // UX finding 2: this control is inert in both directions under a confirmed lock, so its description has to name
      // the control that still clears the flag, otherwise the page explains the lock without a way out of it.
      expect(screen.getByRole('button', { name: 'Turbo OFF' })).toHaveAccessibleDescription(/use "turn off" in the turbo mode warning below/i)

      // F2: Turn off is the exit from a stale flag, so it is present and wired to the PUT, not just announceable.
      fireEvent.click(within(banner).getByRole('button', { name: 'Turn off' }))
      await waitFor(() =>
        expect(fetchMock).toHaveBeenCalledWith(
          `/api/rooms/${ROOM_ID}/turbo-mode`,
          expect.objectContaining({ method: 'PUT', body: JSON.stringify({ enabled: false }) }),
        ),
      )
      // With the stored flag cleared, the contradiction is gone rather than merely re-worded.
      await waitFor(() => expect(screen.queryByRole('region', { name: 'Turbo Mode is disabled' })).not.toBeInTheDocument())
    })

    it('keeps the warning copy and a working Turn off in the banner when nothing is managed', async () => {
      const fetchMock = setupDefaultFetchMock({
        approvals: [],
        rooms: [{ ...seededRooms[0], turboModeEnabled: true }],
        lockedKeys: [],
      })
      renderChatPage()

      const banner = await screen.findByRole('region', { name: 'Turbo Mode is on' })
      expect(banner).toHaveTextContent('Turbo Mode: tools run without approval')

      fireEvent.click(within(banner).getByRole('button', { name: 'Turn off' }))
      await waitFor(() =>
        expect(fetchMock).toHaveBeenCalledWith(
          `/api/rooms/${ROOM_ID}/turbo-mode`,
          expect.objectContaining({ method: 'PUT', body: JSON.stringify({ enabled: false }) }),
        ),
      )
    })

    it('does not let the toggle act while the managed-settings read has not answered', async () => {      setupDefaultFetchMock({ approvals: [], appSettings: () => new Promise<Response>(() => undefined) })
      renderChatPage()

      const toggle = await screen.findByRole('button', { name: 'Turbo OFF' })
      // No flash of an enabled control: the answer is unknown, so enabling is not offered.
      expect(toggle).toBeDisabled()
      // Claiming a lock the backend never reported would be the opposite defect (#830).
      expect(screen.queryByText('Managed by your organization')).not.toBeInTheDocument()
      expect(await screen.findByRole('status', { name: 'Turbo Mode managed state' })).toHaveTextContent(/checking/i)
    })

    it('keeps the toggle inert and offers a retry when the managed-settings read fails', async () => {
      // A read that errored knows nothing: presenting the switch as plainly editable would let a keystroke remove
      // every approval gate on an install that forbids it, so the control stays inert with a visible retry.
      // Two surfaces read GET /api/app-settings (this page and the header pill), so the failure is driven by a flag
      // rather than a call counter: counting would make it luck which component gets the errored answer.
      let settingsUnavailable = true
      setupDefaultFetchMock({
        approvals: [],
        appSettings: () =>
          settingsUnavailable
            ? new Response('boom', { status: 500 })
            : jsonResponse({ keepAwakeEnabled: false, automationEnabled: true, lockedKeys: [] }),
      })
      renderChatPage()

      const toggle = await screen.findByRole('button', { name: 'Turbo OFF' })
      expect(toggle).toBeDisabled()
      // It reports that the state is unknown, without claiming a lock the backend never confirmed (#830).
      expect(screen.queryByText('Managed by your organization')).not.toBeInTheDocument()
      // Named exactly: the page also carries an sr-only role="status" for Turbo announcements, so a loose /Turbo
      // Mode/i name would match two elements as soon as one has been announced.
      const warning = await screen.findByRole('status', { name: 'Turbo Mode managed state' })
      expect(warning).toHaveTextContent(/couldn.t read/i)

      settingsUnavailable = false
      fireEvent.click(within(warning).getByRole('button', { name: 'Retry' }))
      await waitFor(() => expect(toggle).toBeEnabled())
      expect(screen.queryByRole('status', { name: 'Turbo Mode managed state' })).not.toBeInTheDocument()
    })

    it('lets the user turn Turbo off when the managed-state read fails, even though it cannot turn it on', async () => {
      // Review finding on #922: withholding the lock answer must not strand a room that is already running
      // unsupervised. Turning Turbo off only reduces what can run without approval, so it stays reachable.
      const fetchMock = setupDefaultFetchMock({
        approvals: [],
        rooms: [{ ...seededRooms[0], turboModeEnabled: true }],
        appSettings: () => new Response('boom', { status: 500 }),
      })
      renderChatPage()

      const toggle = await screen.findByRole('button', { name: 'Turbo ON' })
      expect(toggle).toBeEnabled()
      // The banner repeats the same control, so prove it is wired to the handler too.
      const banner = await screen.findByRole('region', { name: 'Turbo Mode is on' })

      fireEvent.click(within(banner).getByRole('button', { name: 'Turn off' }))

      await waitFor(() =>
        expect(fetchMock).toHaveBeenCalledWith(
          `/api/rooms/${ROOM_ID}/turbo-mode`,
          expect.objectContaining({ method: 'PUT', body: JSON.stringify({ enabled: false }) }),
        ),
      )
      expect(await screen.findByText('Turbo Mode is off.')).toHaveAttribute('role', 'status')
      // Back to the inert fail-closed state: with the answer still unknown, turning Turbo *on* stays unavailable.
      expect(await screen.findByRole('button', { name: 'Turbo OFF' })).toBeDisabled()
    })

    it('ignores Ctrl+Shift+T when the organization forbids Turbo Mode', async () => {
      const fetchMock = setupDefaultFetchMock({ approvals: [], lockedKeys: ['TurboMode:Allowed'] })
      renderChatPage()
      await screen.findByRole('button', { name: 'Turbo OFF' })

      fireEvent.keyDown(window, { key: 't', ctrlKey: true, shiftKey: true })
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 50))
      })

      expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
      expect(fetchMock).not.toHaveBeenCalledWith(expect.stringContaining('/turbo-mode'), expect.anything())
      expect(screen.getByRole('button', { name: 'Turbo OFF' })).toHaveAttribute('aria-pressed', 'false')
    })
  })

  it('exposes the Turbo Log toggle state with aria-expanded', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const toggle = await screen.findByRole('button', { name: 'Turbo Log' })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(toggle)
    await screen.findByRole('region', { name: 'Turbo Log' })
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
  })

  it('announces a pending approval in an assertive live region', async () => {
    setupDefaultFetchMock()
    renderChatPage()

    await screen.findByText('Deploy to production cluster')
    const region = screen.getByRole('status', { name: 'Approval announcements' })
    await waitFor(() => expect(region).toHaveTextContent(/requests approval/i))
  })

  it('announces a finished bot reply once in a polite live region', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    const region = screen.getByRole('status', { name: 'Reply announcements' })
    expect(region).toBeEmptyDOMElement()
    fireEvent.change(input, { target: { value: 'Please answer' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    await waitFor(() => expect(region).toHaveTextContent(/replied/i))
  })

  it('announces the start of a run once, then its end, in the same polite region', async () => {
    const stream = new TransformStream<Uint8Array, Uint8Array>()
    const writer = stream.writable.getWriter()
    const encoder = new TextEncoder()
    const pushEvent = async (event: unknown) => act(async () => {
      await writer.write(encoder.encode(`data: ${JSON.stringify(event)}\n\n`))
    })
    setupDefaultFetchMock({
      approvals: [],
      onChat: (_url, init) => {
        init?.signal?.addEventListener('abort', () => {
          void writer.abort(new DOMException('The operation was aborted.', 'AbortError')).catch(() => {})
        })
        return new Response(stream.readable, { headers: { 'Content-Type': 'text/event-stream' } })
      },
    })
    renderChatPage()

    const input = await screen.findByRole('textbox', { name: 'Message' })
    await screen.findByText('Hello team, please review our release plan.')
    const region = screen.getByRole('status', { name: 'Reply announcements' })
    fireEvent.change(input, { target: { value: 'Take your time' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    // The activity strip is silent now, so a run that only thinks would otherwise announce nothing at all.
    await waitFor(() => expect(region).toHaveTextContent('Run started'))

    await pushEvent({
      type: 'TEXT_MESSAGE_START',
      messageId: 'msg-hold-1',
      role: 'assistant',
      botId: BOT_RESEARCHER_ID,
      botName: 'Researcher',
    })
    await pushEvent({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'msg-hold-1', delta: 'Half an answer.' })
    expect(region).toHaveTextContent('Run started')

    await pushEvent({
      type: 'TEXT_MESSAGE_END',
      messageId: 'msg-hold-1',
      botId: BOT_RESEARCHER_ID,
      botName: 'Researcher',
      content: 'Half an answer.',
    })
    await pushEvent({ type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'hold-run', reason: 'Completed' })
    await act(async () => {
      await writer.close().catch(() => {})
    })

    // One region, one statement per transition: the start text is replaced, never appended to.
    await waitFor(() => expect(region).toHaveTextContent(/Researcher replied: Half an answer\./))
    expect(region).not.toHaveTextContent('Run started')
  })

  it('announces the start again on a second run in the same room', async () => {
    const stream = new TransformStream<Uint8Array, Uint8Array>()
    const writer = stream.writable.getWriter()
    const encoder = new TextEncoder()
    let sends = 0
    setupDefaultFetchMock({
      approvals: [],
      onChat: (_url, init) => {
        sends += 1
        if (sends === 1) {
          return sseResponse([
            { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-first' },
            { type: 'TEXT_MESSAGE_START', messageId: 'msg-first', role: 'assistant', botId: BOT_RESEARCHER_ID, botName: 'Researcher' },
            { type: 'TEXT_MESSAGE_CONTENT', messageId: 'msg-first', delta: 'First answer.' },
            { type: 'TEXT_MESSAGE_END', messageId: 'msg-first', botId: BOT_RESEARCHER_ID, botName: 'Researcher' },
            { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-first', reason: 'Completed' },
          ])
        }
        // Held open: the start lands while the region still holds the previous reply text.
        init?.signal?.addEventListener('abort', () => {
          void writer.abort(new DOMException('The operation was aborted.', 'AbortError')).catch(() => {})
        })
        return new Response(stream.readable, { headers: { 'Content-Type': 'text/event-stream' } })
      },
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    const region = screen.getByRole('status', { name: 'Reply announcements' })

    fireEvent.change(input, { target: { value: 'First run' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    await waitFor(() => expect(region).toHaveTextContent(/replied/i))
    // Let the first stream's reader finish and clear its abort ref, so the next send opens a run instead of queueing.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0))
    })

    // A live region handed the identical text may stay silent, so the second start must follow a real change.
    fireEvent.change(input, { target: { value: 'Second run' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    await waitFor(() => expect(region).toHaveTextContent('Run started'))

    await act(async () => {
      await writer.write(encoder.encode(`data: ${JSON.stringify({ type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-second', reason: 'Completed' })}\n\n`)).catch(() => {})
      await writer.close().catch(() => {})
    })
    expect(sends).toBe(2)
  })

  it('does not leave the run-start text in the region when no bot replied', async () => {
    setupDefaultFetchMock({
      approvals: [],
      messages: [seededMessages[0]],
      onChat: () => sseResponse([
        { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-quiet', reason: 'Orchestrator finished', turnsCompleted: 0, timestamp: '2026-11-30T10:00:01Z' },
      ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    const region = screen.getByRole('status', { name: 'Reply announcements' })
    fireEvent.change(input, { target: { value: 'hello without a mention' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    // The visible banner carries the reason; the region must not keep saying "Run started" after it ended.
    expect(await screen.findByText(/No bot replied/)).toBeInTheDocument()
    await waitFor(() => expect(region).toBeEmptyDOMElement())
  })

  it('ends a quiet run quietly in a room whose history already holds an older bot reply (issue 560)', async () => {
    // Reproduction: the older reply below is loaded before the run starts, so a run that writes nothing
    // must not pick it up and read it out as if it had just arrived.
    setupDefaultFetchMock({
      approvals: [],
      onChat: () => sseResponse([
        { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-quiet-history', timestamp: '2026-11-30T10:00:00Z' },
        { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-quiet-history', reason: 'Orchestrator finished', turnsCompleted: 0, timestamp: '2026-11-30T10:00:01Z' },
      ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    const region = screen.getByRole('status', { name: 'Reply announcements' })
    await screen.findByText('I checked the checklist and all prerequisites are ready.')
    expect(region).toBeEmptyDOMElement()

    fireEvent.change(input, { target: { value: 'hello without a mention' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText(/No bot replied/)).toBeInTheDocument()
    await waitFor(() => expect(region).toBeEmptyDOMElement())
    expect(region).not.toHaveTextContent('I checked the checklist')
  })

  it('still announces the reply of the current run when older replies are in the history (issue 560)', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () => sseResponse([
        { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-fresh', timestamp: '2026-11-30T10:00:00Z' },
        { type: 'TEXT_MESSAGE_START', messageId: 'msg-fresh', role: 'assistant', botId: BOT_RESEARCHER_ID, botName: 'Researcher', timestamp: '2026-11-30T10:00:01Z' },
        { type: 'TEXT_MESSAGE_CONTENT', messageId: 'msg-fresh', delta: 'Fresh answer from this run.', timestamp: '2026-11-30T10:00:02Z' },
        { type: 'TEXT_MESSAGE_END', messageId: 'msg-fresh', botId: BOT_RESEARCHER_ID, botName: 'Researcher', timestamp: '2026-11-30T10:00:03Z' },
        { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-fresh', reason: 'Completed', turnsCompleted: 1, timestamp: '2026-11-30T10:00:04Z' },
      ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    const region = screen.getByRole('status', { name: 'Reply announcements' })
    await screen.findByText('I checked the checklist and all prerequisites are ready.')

    fireEvent.change(input, { target: { value: 'Please answer' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    await waitFor(() => expect(region).toHaveTextContent('Researcher replied: Fresh answer from this run.'))
    expect(region).not.toHaveTextContent('I checked the checklist')
  })

  it('announces the start again when a second run also replies nothing (issue 560)', async () => {
    const quietEvents = () => [
      { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-quiet-1', timestamp: '2026-11-30T10:00:00Z' },
      { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-quiet-1', reason: 'Orchestrator finished', turnsCompleted: 0, timestamp: '2026-11-30T10:00:01Z' },
    ]
    const stream = new TransformStream<Uint8Array, Uint8Array>()
    const writer = stream.writable.getWriter()
    let sends = 0
    setupDefaultFetchMock({
      approvals: [],
      onChat: (_url, init) => {
        sends += 1
        if (sends === 1) return sseResponse(quietEvents())
        // Held open: the start of the second run lands while the region holds whatever the first left behind.
        init?.signal?.addEventListener('abort', () => {
          void writer.abort(new DOMException('The operation was aborted.', 'AbortError')).catch(() => {})
        })
        return new Response(stream.readable, { headers: { 'Content-Type': 'text/event-stream' } })
      },
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    const region = screen.getByRole('status', { name: 'Reply announcements' })
    await screen.findByText('I checked the checklist and all prerequisites are ready.')

    fireEvent.change(input, { target: { value: 'first quiet run' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    expect(await screen.findByText(/No bot replied/)).toBeInTheDocument()
    await waitFor(() => expect(region).toBeEmptyDOMElement())
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0))
    })

    fireEvent.change(input, { target: { value: 'second quiet run' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    await waitFor(() => expect(region).toHaveTextContent('Run started'))
    expect(region).not.toHaveTextContent('I checked the checklist')
    expect(sends).toBe(2)

    await act(async () => {
      await writer.close().catch(() => {})
    })
  })

  it('does not announce the room that was left when a run ends on a room switch (issue 562)', async () => {
    // Reproduction: entering another room sets isStreaming false before that room's history arrives
    // (useRoomChat.ts:228 vs :245), so the end-of-run lookup still sees the previous room's messages.
    // Without the room check it announces the old room's reply into the new room's live region.
    const stream = new TransformStream<Uint8Array, Uint8Array>()
    const writer = stream.writable.getWriter()
    const encoder = new TextEncoder()
    let releaseOtherRoomHistory: (() => void) | undefined
    const otherRoomHistoryPending = new Promise<void>((resolve) => {
      releaseOtherRoomHistory = resolve
    })
    const send = async (events: unknown[]) => {
      await act(async () => {
        await writer.write(encoder.encode(events.map((e) => `data: ${JSON.stringify(e)}\n\n`).join('')))
      })
    }
    setupDefaultFetchMock({
      approvals: [],
      rooms: [seededRooms[0], { ...seededRooms[0], id: ROOM_OPS_ID, name: '#ops' }],
      otherRoomHistoryPending,
      otherRoomMessages: [{ ...seededMessages[0], id: 'ops-msg-1', chatRoomId: ROOM_OPS_ID, content: 'Ops room history message.' }],
      onChat: (_url, init) => {
        init?.signal?.addEventListener('abort', () => {
          void writer.abort(new DOMException('The operation was aborted.', 'AbortError')).catch(() => {})
        })
        return new Response(stream.readable, { headers: { 'Content-Type': 'text/event-stream' } })
      },
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    const region = screen.getByRole('status', { name: 'Reply announcements' })

    fireEvent.change(input, { target: { value: 'Please answer' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    await send([
      { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-switch' },
      { type: 'TEXT_MESSAGE_START', messageId: 'msg-switch', role: 'assistant', botId: BOT_RESEARCHER_ID, botName: 'Researcher' },
      { type: 'TEXT_MESSAGE_CONTENT', messageId: 'msg-switch', delta: 'Answer written in #generale.' },
      { type: 'TEXT_MESSAGE_END', messageId: 'msg-switch', botId: BOT_RESEARCHER_ID, botName: 'Researcher' },
    ])
    // The reply is on screen and the run stream is still open: the switch happens mid-run.
    expect(await screen.findByText('Answer written in #generale.')).toBeInTheDocument()

    fireEvent.click(await screen.findByRole('button', { name: /^#ops/i }))
    await act(async () => {
      releaseOtherRoomHistory?.()
    })
    expect(await screen.findByText('Ops room history message.')).toBeInTheDocument()

    // The polite region belongs to the room on screen: the answer of the room that was left must not be read out.
    expect(region).not.toHaveTextContent('Answer written in #generale.')
    await act(async () => {
      await writer.close().catch(() => {})
    })
  })

  it('announces the reply of a run this client only followed (issue 564)', async () => {
    // Reproduction: the run was started elsewhere (another tab or the automation), so this client never
    // streams it; opening the room sets recovery='following' (useRoomChat.ts:250) and the run status is
    // polled. The reply is not in history while the run is active, so only the end-of-run refetch brings it.
    let runFinished = false
    const finishedMessage = {
      ...seededMessages[1],
      id: 'msg-followed-1',
      content: 'Answer written while this client was away.',
      createdAt: '2026-11-27T10:07:00Z',
    }
    setupDefaultFetchMock({
      approvals: [],
      messages: () => (runFinished ? [...seededMessages, finishedMessage] : seededMessages),
      runStatus: () =>
        runFinished
          ? { isRunning: false }
          : {
              isRunning: true,
              activeTurn: {
                messageId: 'msg-followed-turn',
                botId: BOT_RESEARCHER_ID,
                botName: 'Researcher',
                content: '',
                toolCalls: [],
                startedAt: '2026-11-27T10:06:30Z',
              },
            },
    })
    // Every wait in this test is timer-driven, so nothing may poll the DOM with waitFor/findBy while the
    // timers are faked: advance them explicitly and assert synchronously instead (useRoomChat.test.ts pattern).
    vi.useFakeTimers()
    try {
      renderChatPage()
      const flush = async (ms: number) => {
        await act(async () => {
          await vi.advanceTimersByTimeAsync(ms)
        })
      }
      await flush(0)

      const region = screen.getByRole('status', { name: 'Reply announcements' })
      expect(screen.getByText('I checked the checklist and all prerequisites are ready.')).toBeInTheDocument()
      // Following a run the client never streams makes isStreaming true (useRoomChat.ts:937), so the start is
      // announced and the loaded history - including its older reply - is not.
      expect(region).toHaveTextContent('Run started')
      expect(region).not.toHaveTextContent('I checked the checklist')

      // The followed run ends server-side; the next recovery poll is what lets the client notice.
      runFinished = true
      await flush(3000)
      await flush(0)

      expect(region).toHaveTextContent('Researcher replied: Answer written while this client was away.')
      expect(region).not.toHaveTextContent('I checked the checklist')
    } finally {
      vi.useRealTimers()
    }
  })

  it('announces a run that finishes inside the reconnect window (issue 570)', async () => {
    // Reproduction: the status probe that opens the room fails (#566), so recovery becomes 'reconnecting'
    // (useRoomChat.ts:259-264) - a state the exposed isStreaming never reflects (:948). When the poll then
    // reports the run finished, the reply is merged into history (:326-329) in the same commit that clears
    // recovery, so ChatPage sees no streaming edge (:467) and the reply lands silently.
    let runFinished = false
    const finishedMessage = {
      ...seededMessages[1],
      id: 'msg-reconnect-1',
      content: 'Answer written during the reconnect gap.',
      createdAt: '2026-11-27T10:07:30Z',
    }
    setupDefaultFetchMock({
      approvals: [],
      messages: () => (runFinished ? [...seededMessages, finishedMessage] : seededMessages),
      // First probe (room open) errors -> status unknown; every poll after it answers.
      onStatus: (call) => (call === 1 ? jsonResponse({ error: 'boom' }, 500) : jsonResponse({ isRunning: false })),
    })
    // Every wait in this test is timer-driven, so nothing may poll the DOM with waitFor/findBy while the
    // timers are faked: advance them explicitly and assert synchronously (useRoomChat.test.ts pattern).
    vi.useFakeTimers()
    try {
      renderChatPage()
      const flush = async (ms: number) => {
        await act(async () => {
          await vi.advanceTimersByTimeAsync(ms)
        })
      }
      await flush(0)

      const region = screen.getByRole('status', { name: 'Reply announcements' })
      // Only the history that was already on screen, and nothing announced for it.
      expect(screen.getByText('I checked the checklist and all prerequisites are ready.')).toBeInTheDocument()
      expect(region).toBeEmptyDOMElement()

      // The run ends while the client is only reconnecting; the next poll is what lets it notice.
      runFinished = true
      await flush(3000)
      await flush(0)

      // The reply is on screen, so the poll loaded it: what must not be missing is the announcement.
      expect(screen.getByText('Answer written during the reconnect gap.')).toBeInTheDocument()
      expect(region).toHaveTextContent('Researcher replied: Answer written during the reconnect gap.')
      expect(region).not.toHaveTextContent('I checked the checklist')
    } finally {
      vi.useRealTimers()
    }
  })

  it('announces nothing for a reconnect blip in a room with no run (issue 570)', async () => {
    // The negative acceptance criterion: a fixed announcement must stay fail-closed. Here the probe fails and
    // the poll proves the room is idle, so there is no new reply - the region must not claim anything.
    setupDefaultFetchMock({
      approvals: [],
      onStatus: (call) => (call === 1 ? jsonResponse({ error: 'boom' }, 500) : jsonResponse({ isRunning: false })),
    })
    vi.useFakeTimers()
    try {
      renderChatPage()
      const flush = async (ms: number) => {
        await act(async () => {
          await vi.advanceTimersByTimeAsync(ms)
        })
      }
      await flush(0)
      await flush(3000)
      await flush(0)

      const region = screen.getByRole('status', { name: 'Reply announcements' })
      expect(screen.getByText('I checked the checklist and all prerequisites are ready.')).toBeInTheDocument()
      expect(region).toBeEmptyDOMElement()
    } finally {
      vi.useRealTimers()
    }
  })

  it('tells the user when a run ends without any bot replying', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () => sseResponse([
        { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-0', timestamp: '2026-11-30T10:00:00Z' },
        { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-0', reason: 'Orchestrator finished', turnsCompleted: 0, timestamp: '2026-11-30T10:00:01Z' },
      ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'hello without a mention' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText(/No bot replied/)).toBeInTheDocument()
  })

  it('overlays the actions of a user bubble instead of reserving an empty header row (issue 417)', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const text = await screen.findByText('Hello team, please review our release plan.')
    const bubble = text.closest('div.rounded-2xl') as HTMLElement
    const copy = within(bubble).getByRole('button', { name: 'Copy message' })
    // Absolutely positioned: it takes no height, so a one-line bubble fits its text.
    expect(copy.closest('.absolute')).not.toBeNull()
    expect(bubble.querySelector(':scope > div.flex.items-start')).toBeNull()
  })

  it('confirms a copy and reports a clipboard failure without an unhandled rejection', async () => {
    setupDefaultFetchMock({ approvals: [] })
    const writeText = vi.fn().mockResolvedValueOnce(undefined).mockRejectedValueOnce(new Error('denied'))
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    renderChatPage()

    await screen.findByText('Hello team, please review our release plan.')
    const [copy] = screen.getAllByRole('button', { name: 'Copy message' })
    fireEvent.click(copy)
    await waitFor(() => expect(screen.getAllByText('Copied').length).toBeGreaterThan(0))

    fireEvent.click(copy)
    expect(await screen.findByText(/Could not copy the message/)).toBeInTheDocument()
  })

  it('shows the remaining characters near the limit and blocks sending above it', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'short' } })
    expect(screen.queryByText(/characters left/i)).not.toBeInTheDocument()

    fireEvent.change(input, { target: { value: 'a'.repeat(95_000) } })
    expect(screen.getByText(/5,000 characters left/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Send' })).toBeEnabled()

    fireEvent.change(input, { target: { value: 'a'.repeat(100_001) } })
    expect(screen.getByText(/1 character over the limit/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled()
    expect(input).toHaveAttribute('aria-invalid', 'true')
  })

  it('opens the Turbo Log panel', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    fireEvent.click(await screen.findByRole('button', { name: 'Turbo Log' }))

    expect(await screen.findByRole('region', { name: 'Turbo Log' })).toBeInTheDocument()
    expect(screen.getByText(/Turbo Mode does not gate tool calls/)).toBeInTheDocument()
  })

  it('shows a live escalation toast with a link to the approval card', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () => sseResponse([
        {
          type: 'CUSTOM',
          name: 'APPROVAL_REQUIRED',
          value: {
            approvalId: APPROVAL_ID,
            roomId: ROOM_ID,
            botId: BOT_CRITIC_ID,
            botName: 'Critic',
            title: 'Review destructive command',
            rationale: 'Turbo Mode Supervisor: Force push requires approval.',
            impact: 'Repository history changes.',
            supervisorReason: 'Force push requires human approval.',
          },
          timestamp: '2026-11-27T10:08:00Z',
        },
        { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-1', reason: 'Completed', timestamp: '2026-11-27T10:08:01Z' },
      ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    fireEvent.change(input, { target: { value: 'run this' } })
    fireEvent.click(screen.getByRole('button', { name: /send/i }))

    expect(await screen.findByText(/Turbo Mode blocked a tool call/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Review' })).toBeInTheDocument()
    expect(document.getElementById(`approval-${APPROVAL_ID}`)).toBeInTheDocument()
  })

  it('shows @mention suggestion dropdown and inserts selected bot name', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: '@Res' } })

    const option = await screen.findByRole('option', { name: /Researcher/i })
    fireEvent.click(option)

    expect(input).toHaveValue('@Researcher ')
  })

  it('renders a pending ApprovalCard loaded from SQLite and resolves it on Approve', async () => {
    let resolvedBody: unknown = null
    setupDefaultFetchMock({
      onResolve: (_url, init) => {
        resolvedBody = init?.body ? JSON.parse(String(init.body)) : null
      },
    })
    renderChatPage()

    expect(await screen.findByText('Deploy to production cluster')).toBeInTheDocument()
    expect(screen.getByText('Database migration must run before traffic switch.')).toBeInTheDocument()
    expect(screen.getByText('Brief 5-second downtime during migration.')).toBeInTheDocument()

    const approveButton = screen.getByRole('button', { name: /approve/i })
    fireEvent.click(approveButton)

    await waitFor(() => {
      expect(resolvedBody).toEqual({ approved: true, comment: null })
    })
    expect(await screen.findByText(/approved/i)).toBeInTheDocument()
  })

  it('shows the explicit reason when a run stops on a turn or token limit', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () =>
        sseResponse([
          { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-1', timestamp: '2026-11-30T10:00:00Z' },
          {
            type: 'RUN_FINISHED',
            threadId: ROOM_ID,
            runId: 'run-1',
            reason: 'Token limit reached (12000/10000, estimated)',
            turnsCompleted: 3,
            limitReached: true,
            timestamp: '2026-11-30T10:00:05Z',
          },
        ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'Long task' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    const notice = await screen.findByRole('status', { name: /run stopped/i })
    expect(notice).toHaveTextContent('Token limit reached (12000/10000, estimated)')
  })

  it.each(['Approval rejected', 'Approval expired'])('tells the user why the run stopped: %s', async (reason) => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () =>
        sseResponse([
          { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-2', timestamp: '2026-11-30T10:00:00Z' },
          {
            type: 'RUN_FINISHED',
            threadId: ROOM_ID,
            runId: 'run-2',
            reason,
            turnsCompleted: 1,
            timestamp: '2026-11-30T10:00:05Z',
          },
        ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'Delete the temp file' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    const notice = await screen.findByRole('status', { name: /run stopped/i })
    expect(notice).toHaveTextContent(`${reason}. The bot did not continue.`)
  })

  it('shows "Room is busy" on 409 and replaces the active run only when the user asks', async () => {
    const chatBodies: unknown[] = []
    setupDefaultFetchMock({
      approvals: [],
      onChat: (_url, init) => {
        chatBodies.push(JSON.parse(String(init?.body)))
        return chatBodies.length === 1
          ? jsonResponse({ error: 'Room is busy: a run is already in progress (possibly in another tab). Stop it or replace it.' }, 409)
          : sseResponse([
              { type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'run-2', reason: 'Completed', turnsCompleted: 1, timestamp: '2026-11-30T10:00:05Z' },
            ])
      },
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'From the second tab' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Room is busy')
    fireEvent.click(screen.getByRole('button', { name: /replace the running run/i }))

    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
    expect(chatBodies).toEqual([
      { message: 'From the second tab', replaceActiveRun: false },
      { message: 'From the second tab', replaceActiveRun: true },
    ])
  })

  it('shows MCP discovery failures instead of silently running without tools', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () =>
        sseResponse([
          { type: 'RUN_ERROR', threadId: ROOM_ID, runId: 'run-2', message: "Could not load tools from MCP server 'Docs'. Check its connection and plugin settings.", timestamp: '2026-11-30T10:00:00Z' },
        ]),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'Use the docs' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByRole('alert')).toHaveTextContent("Could not load tools from MCP server 'Docs'")
  })

  it('offers Open endpoint settings and Retry when the endpoint is unreachable (issue 411)', async () => {
    let calls = 0
    setupDefaultFetchMock({
      approvals: [],
      onChat: () => {
        calls += 1
        return sseResponse([
          { type: 'RUN_ERROR', threadId: ROOM_ID, runId: `run-${calls}`, message: "LLM endpoint 'default-llm' is unreachable (network error)", timestamp: '2026-11-30T10:00:00Z' },
        ])
      },
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'hello' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    const alert = await screen.findByRole('alert')
    expect(within(alert).getByRole('link', { name: /open endpoint settings/i })).toHaveAttribute('href', '/settings?tab=endpoints')
    fireEvent.click(within(alert).getByRole('button', { name: /retry/i }))
    await waitFor(() => expect(calls).toBe(2))
  })

  it('streams AG-UI bot responses when sending a message', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    fireEvent.change(input, { target: { value: 'Please summarize the status' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText('Please summarize the status')).toBeInTheDocument()
    expect(await screen.findByText('Streamed reply from Researcher.')).toBeInTheDocument()
  })

  it.each(['completion', 'stop'])('restores composer focus after stream %s, but not during streaming', async (ending) => {
    const stream = new TransformStream<Uint8Array, Uint8Array>()
    const writer = stream.writable.getWriter()
    const encoder = new TextEncoder()
    const pushEvent = async (event: unknown) => act(async () => {
      await writer.write(encoder.encode(`data: ${JSON.stringify(event)}\n\n`))
    })
    setupDefaultFetchMock({
      approvals: [],
      onChat: (_url, init) => {
        // Like a real fetch, abort errors the body; otherwise closing it after Stop looks like a cut stream
        // and the hook enters 'following' recovery, which re-disables the composer (flaky focus timing).
        init?.signal?.addEventListener('abort', () => {
          void writer.abort(new DOMException('The operation was aborted.', 'AbortError')).catch(() => {})
        })
        return new Response(stream.readable, {
          headers: { 'Content-Type': 'text/event-stream' },
        })
      },
    })
    renderChatPage()

    const input = await screen.findByRole('textbox', { name: 'Message' })
    await waitFor(() => expect(input).toHaveFocus())
    fireEvent.change(input, { target: { value: 'Continue the conversation' } })
    const send = screen.getByRole('button', { name: 'Send' })
    send.focus()
    fireEvent.click(send)

    const stop = await screen.findByRole('button', { name: 'Stop' })
    stop.focus()
    await pushEvent({
      type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'focus-run',
    })
    await screen.findByRole('group', { name: 'Active agents' })
    expect(input).toBeEnabled() // the composer stays usable during a run: messages queue (issue 375)
    expect(screen.getByRole('button', { name: 'Send' })).toBeDisabled() // empty input: nothing to send
    expect(screen.getByRole('button', { name: 'Queue for later' })).toBeDisabled()
    expect(stop).toHaveFocus()

    if (ending === 'stop') {
      fireEvent.click(stop)
    } else {
      await pushEvent({
        type: 'RUN_FINISHED', threadId: ROOM_ID, runId: 'focus-run', reason: 'Completed',
      })
    }
    await waitFor(() => expect(input).not.toBeDisabled())
    await act(async () => { await writer.close().catch(() => {}) }) // already errored after Stop
    expect(input).not.toBeDisabled() // no stream-recovery round-trip after a finished or stopped run
    await waitFor(() => expect(input).toHaveFocus())
  })

  it('stops an active stream and returns to the message composer', async () => {
    const onStop = vi.fn()
    const fetchMock = setupDefaultFetchMock({
      approvals: [],
      onStop,
      onChat: (_url, init) => new Response(new ReadableStream({
        start(controller) {
          init?.signal?.addEventListener('abort', () =>
            controller.error(new DOMException('The operation was aborted.', 'AbortError')),
          )
        },
      })),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    fireEvent.change(input, { target: { value: 'Please stop this run' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })
    fireEvent.click(await screen.findByRole('button', { name: 'Stop' }))

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(
      `/api/rooms/${ROOM_ID}/stop`,
      expect.objectContaining({ method: 'POST' }),
    ))
    expect(onStop).toHaveBeenCalledOnce()
    expect(await screen.findByRole('button', { name: 'Send' })).toBeInTheDocument()
    expect(input).toBeEnabled()
  })

  it('keeps the typed prompt in the composer when the server refuses the send', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () => new Response(JSON.stringify({ error: 'Too many requests. Retry in 25 s.' }), {
        status: 429,
        headers: { 'Content-Type': 'application/json' },
      }),
    })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await screen.findByText('Hello team, please review our release plan.')
    fireEvent.change(input, { target: { value: 'This is a long prompt I do not want to lose' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText(/Too many requests/)).toBeInTheDocument()
    await waitFor(() => expect(input).toHaveValue('This is a long prompt I do not want to lose'))
  })

  it('explains why nothing is sent in a mention-only room when the message has no @mention', async () => {
    const onChat = vi.fn(() => new Response('', { status: 200 }))
    setupDefaultFetchMock({ approvals: [], rooms: [{ ...seededRooms[0], mentionOnly: true }], onChat })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/replies only to @mentions/i)
    fireEvent.change(input, { target: { value: 'Does anyone know?' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText(/only replies to @mentions/i)).toBeInTheDocument()
    expect(onChat).not.toHaveBeenCalled()
  })

  it.each(['@Nobody are you there?', 'mail me at a@Researcher.dev'])(
    'treats "%s" as having no room-bot mention in a mention-only room',
    async (text) => {
      const onChat = vi.fn(() => new Response('', { status: 200 }))
      setupDefaultFetchMock({ approvals: [], rooms: [{ ...seededRooms[0], mentionOnly: true }], onChat })
      renderChatPage()

      const input = await screen.findByPlaceholderText(/replies only to @mentions/i)
      fireEvent.change(input, { target: { value: text } })
      fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

      expect(await screen.findByText(/only replies to @mentions/i)).toBeInTheDocument()
      expect(onChat).not.toHaveBeenCalled()
    },
  )

  it.each(['(@researcher) can you check?', 'Thoughts, @Critic?'])(
    'sends "%s" in a mention-only room because it mentions a room bot',
    async (text) => {
      const onChat = vi.fn(() => sseResponse([]))
      setupDefaultFetchMock({ approvals: [], rooms: [{ ...seededRooms[0], mentionOnly: true }], onChat })
      renderChatPage()

      const input = await screen.findByPlaceholderText(/replies only to @mentions/i)
      fireEvent.change(input, { target: { value: text } })
      fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

      await waitFor(() => expect(onChat).toHaveBeenCalled())
      expect(screen.queryByText(/only replies to @mentions/i)).not.toBeInTheDocument()
    },
  )

  it('interleaves approvals chronologically with messages by createdAt', async () => {
    const midApproval = [
      {
        ...seededApprovals[0],
        createdAt: '2026-11-27T10:05:05Z',
      },
    ]
    setupDefaultFetchMock({ approvals: midApproval })
    renderChatPage()

    const firstMsg = await screen.findByText('Hello team, please review our release plan.')
    const approvalTitle = await screen.findByText('Deploy to production cluster')
    const secondMsg = await screen.findByText('I checked the checklist and all prerequisites are ready.')

    expect(
      firstMsg.compareDocumentPosition(approvalTitle) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy()
    expect(
      approvalTitle.compareDocumentPosition(secondMsg) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy()
  })

  it('opens a 1-to-1 direct bot chat when clicking a bot in the Bots sidebar', async () => {
    const spy = setupDefaultFetchMock({ approvals: [] })
    const origImpl = spy.getMockImplementation()!
    const directRoomId = '11111111-1111-1111-1111-888888888888'

    spy.mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.endsWith(`/api/rooms/direct/${BOT_CRITIC_ID}`) && method === 'POST') {
        return jsonResponse({
          id: directRoomId,
          name: 'Critic',
          maxConsecutiveTurns: 1,
          pluginBindingsJson: '[]',
          isDirect: true,
          directBotId: BOT_CRITIC_ID,
          createdAt: '2026-11-27T11:00:00Z',
          bots: [
            {
              id: BOT_CRITIC_ID,
              name: 'Critic',
              roleDescription: 'Reviews ideas for risks and edge cases.',
              avatarIcon: 'ShieldAlert',
              avatarColor: '#f43f5e',
              isEnabled: true,
              displayOrder: 0,
            },
          ],
        })
      }
      if (url.includes(`/api/rooms/${directRoomId}/messages`) && method === 'GET') {
        return jsonResponse([])
      }
      if (url.includes(`/api/rooms/${directRoomId}/approvals`) && method === 'GET') {
        return jsonResponse([])
      }
      return origImpl(input, init)
    })

    renderChatPage()

    const directBotsNav = await screen.findByRole('navigation', { name: /direct bot chats/i })
    const criticBtn = await waitFor(() => {
      const btn = directBotsNav.querySelector('button:nth-of-type(2)')
      expect(btn).not.toBeNull()
      return btn!
    })
    fireEvent.click(criticBtn)

    expect(await screen.findByPlaceholderText('Message Critic...')).toBeInTheDocument()
  })

  it('renders inline tool-call status pills for TOOL_CALL_START and TOOL_CALL_END events', async () => {
    setupDefaultFetchMock({
      approvals: [],
      onChat: () =>
        sseResponse([
          { type: 'RUN_STARTED', threadId: ROOM_ID, runId: 'run-tc', timestamp: '2026-11-27T10:15:00Z' },
          {
            type: 'TEXT_MESSAGE_START',
            messageId: 'msg-tc-1',
            role: 'assistant',
            botId: BOT_RESEARCHER_ID,
            botName: 'Researcher',
            avatarIcon: 'Search',
            avatarColor: '#6366f1',
            timestamp: '2026-11-27T10:15:01Z',
          },
          {
            type: 'TOOL_CALL_START',
            toolCallId: 'tc-1',
            toolCallName: 'web_search',
            parentMessageId: 'msg-tc-1',
            timestamp: '2026-11-27T10:15:02Z',
          },
          {
            type: 'TOOL_CALL_END',
            toolCallId: 'tc-1',
            toolCallName: 'web_search',
            parentMessageId: 'msg-tc-1',
            timestamp: '2026-11-27T10:15:03Z',
          },
          {
            type: 'TOOL_CALL_START',
            toolCallId: 'tc-2',
            toolCallName: 'cli_run_agent',
            parentMessageId: 'msg-tc-1',
            timestamp: '2026-11-27T10:15:03Z',
          },
          {
            type: 'TOOL_CALL_END',
            toolCallId: 'tc-2',
            toolCallName: 'cli_run_agent',
            parentMessageId: 'msg-tc-1',
            status: 'failed',
            error: "CLI 'agy' exited with code 1: boom",
            timestamp: '2026-11-27T10:15:03Z',
          },
          {
            type: 'TEXT_MESSAGE_CONTENT',
            messageId: 'msg-tc-1',
            delta: 'Found latest docs.',
            timestamp: '2026-11-27T10:15:04Z',
          },
          {
            type: 'TEXT_MESSAGE_END',
            messageId: 'msg-tc-1',
            botId: BOT_RESEARCHER_ID,
            botName: 'Researcher',
            timestamp: '2026-11-27T10:15:05Z',
          },
          {
            type: 'RUN_FINISHED',
            threadId: ROOM_ID,
            runId: 'run-tc',
            reason: 'Orchestrator finished',
            turnsCompleted: 1,
            timestamp: '2026-11-27T10:15:06Z',
          },
        ]),
    })

    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await waitFor(() => expect(input).not.toBeDisabled())
    fireEvent.change(input, { target: { value: 'Check docs' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText('Used web_search')).toBeInTheDocument()
    expect(await screen.findByText("Failed: cli_run_agent (CLI 'agy' exited with code 1: boom)")).toBeInTheDocument()
    expect(await screen.findByText('Found latest docs.')).toBeInTheDocument()
  })

  it('shows live active agent status strip while agents are working and clears on RUN_FINISHED', async () => {
    let controller!: ReadableStreamDefaultController<Uint8Array>
    const encoder = new TextEncoder()
    const stream = new ReadableStream<Uint8Array>({
      start(c) {
        controller = c
      },
    })

    setupDefaultFetchMock({
      approvals: [],
      onChat: () =>
        new Response(stream, {
          status: 200,
          headers: { 'Content-Type': 'text/event-stream' },
        }),
    })

    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    await waitFor(() => expect(input).not.toBeDisabled())
    fireEvent.change(input, { target: { value: 'Investigate bug' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    const pushEvent = (ev: unknown) => {
      controller.enqueue(encoder.encode(`data: ${JSON.stringify(ev)}\n\n`))
    }

    pushEvent({
      type: 'RUN_STARTED',
      threadId: ROOM_ID,
      runId: 'run-live',
      timestamp: '2026-11-27T10:20:00Z',
    })
    pushEvent({
      type: 'TEXT_MESSAGE_START',
      messageId: 'msg-live-1',
      role: 'assistant',
      botId: BOT_RESEARCHER_ID,
      botName: 'Researcher',
      avatarIcon: 'Search',
      avatarColor: '#6366f1',
      timestamp: '2026-11-27T10:20:01Z',
    })

    await waitFor(() => {
      const statusBar = screen.getByRole('group', { name: /active agents/i })
      expect(statusBar).toHaveTextContent('Researcher')
      expect(statusBar).toHaveTextContent('Thinking...')
    })

    pushEvent({
      type: 'TOOL_CALL_START',
      toolCallId: 'tc-live-1',
      toolCallName: 'web_search',
      parentMessageId: 'msg-live-1',
      timestamp: '2026-11-27T10:20:02Z',
    })

    await waitFor(() => {
      expect(screen.getByRole('group', { name: /active agents/i })).toHaveTextContent(
        'Running web_search...',
      )
    })

    pushEvent({
      type: 'RUN_FINISHED',
      threadId: ROOM_ID,
      runId: 'run-live',
      reason: 'Done',
      turnsCompleted: 1,
      timestamp: '2026-11-27T10:20:03Z',
    })
    controller.close()

    await waitFor(() => {
      expect(screen.queryByRole('group', { name: /active agents/i })).not.toBeInTheDocument()
    })
  })

  it('renders safe https Markdown links and blocks javascript: URLs', async () => {
    setupDefaultFetchMock({
      approvals: [],
      messages: [
        {
          id: 'msg-links',
          chatRoomId: ROOM_ID,
          role: 'assistant',
          botDefinitionId: BOT_RESEARCHER_ID,
          senderName: 'Researcher',
          content: 'Check [Docs](https://example.com/docs) and [XSS](javascript:alert(1)).',
          createdAt: '2026-11-27T10:06:00Z',
        },
      ],
    })
    renderChatPage()

    const safeLink = await screen.findByRole('link', { name: 'Docs' })
    expect(safeLink).toHaveAttribute('href', 'https://example.com/docs')
    expect(safeLink).toHaveAttribute('rel', 'noopener noreferrer')
    expect(screen.queryByRole('link', { name: 'XSS' })).not.toBeInTheDocument()
  })

  // Issue 553: messages held with "Queue for later" are client-side only, so editing one must hand its
  // text back to the composer instead of opening a second editor the user has to learn about.
  async function holdAMessage(text: string) {
    setupDefaultFetchMock({ approvals: [], runStatus: { isRunning: true } })
    renderChatPage()
    const composer = await screen.findByRole('button', { name: 'Queue for later' })
    const field = screen.getByRole('textbox', { name: 'Message' })
    fireEvent.change(field, { target: { value: text } })
    fireEvent.click(composer)
    expect(await screen.findByLabelText(`Cancel queued message: ${text.slice(0, 40)}`)).toBeInTheDocument()
    return field
  }

  it('edits a held message by moving its text back into the composer and dropping the row', async () => {
    const field = await holdAMessage('Summarise the open approvals.')

    fireEvent.click(await screen.findByRole('button', { name: `Edit queued message: ${'Summarise the open approvals.'.slice(0, 40)}` }))

    await waitFor(() => expect(field).toHaveValue('Summarise the open approvals.'))
    expect(screen.queryByLabelText(/queued message: Summarise/)).not.toBeInTheDocument()
  })

  it('keeps an unsent draft when a held message is edited into a dirty composer', async () => {
    const field = await holdAMessage('Summarise the open approvals.')
    fireEvent.change(field, { target: { value: 'My half-written note.' } })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))

    // The draft is the user's own unsent work: appending is recoverable, overwriting it silently is not.
    await waitFor(() =>
      expect(field).toHaveValue('My half-written note.\n\nSummarise the open approvals.'),
    )
  })

  it('names the held message controls after their text, next to the existing Cancel button', async () => {
    await holdAMessage('Summarise the open approvals.')

    const excerpt = 'Summarise the open approvals.'.slice(0, 40)
    expect(screen.getByRole('button', { name: `Edit queued message: ${excerpt}` })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: `Cancel queued message: ${excerpt}` })).toBeInTheDocument()
  })

  it('drops a held message without sending it and never calls the chat endpoint for it', async () => {
    const fetchMock = setupDefaultFetchMock({ approvals: [], runStatus: { isRunning: true } })
    renderChatPage()
    const field = await screen.findByRole('textbox', { name: 'Message' })
    await screen.findByRole('button', { name: 'Queue for later' })
    fireEvent.change(field, { target: { value: 'Delete me before it is sent.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Queue for later' }))
    await screen.findByLabelText(/Cancel queued message: Delete me before/)

    fireEvent.click(screen.getByRole('button', { name: 'Cancel queued message: Delete me before it is sent.' }))

    await waitFor(() => expect(screen.queryByLabelText(/queued message/i)).not.toBeInTheDocument())

    // The row must disappear without being delivered: nothing may POST to the room's /chat endpoint.
    const posted = fetchMock.mock.calls.filter(([input, init]) => {
      const url = typeof input === 'string' ? input : input.toString()
      return url.includes('/chat') && (init?.method ?? 'GET').toUpperCase() === 'POST'
    })
    expect(posted).toHaveLength(0)
  })

  // Issue 682: the #675 mount ceiling was asserted only in e2e/perf.spec.ts, which needs a real browser and so
  // runs only in CI. These cover the same contracts in jsdom against the code that does the slicing
  // (ChatPage.tsx:459-467), not the pure window math, which src/transcriptWindow.test.ts already covers.
  describe('transcript mount ceiling (#675, #682)', () => {
    const PAGE = MESSAGE_PAGE_SIZE
    const TOTAL = PAGE * 5
    /** What may be mounted at once: the window, in messages. */
    const CEILING = PAGE * TRANSCRIPT_MOUNTED_PAGE_LIMIT
    // Strictly increasing createdAt, oldest first: `loadOlder` pages by the oldest mounted message's timestamp.
    const pagedMessages = Array.from({ length: TOTAL }, (_, index) => ({
      id: `paged-${index}`,
      chatRoomId: ROOM_ID,
      role: index % 2 ? 'assistant' : 'user',
      botDefinitionId: index % 2 ? BOT_RESEARCHER_ID : null,
      senderName: index % 2 ? 'Researcher' : 'User',
      content: labelFor(index),
      createdAt: new Date(Date.UTC(2026, 0, 1, 0, 0, 0) + index * 60_000).toISOString(),
    }))
    // Zero-padded, so filtering for one message can never match another.
    function labelFor(index: number) {
      return `Transcript message ${String(index).padStart(4, '0')}`
    }
    const OLDER_REQUEST_FAILURE_MESSAGE = 'The older messages request failed.'
    // Flips the history endpoint's `before` pages to 500, so a test can exercise a failed "load older".
    let failOlderRequests = false

    /**
     * Answers the history endpoint the way the server does (`?limit=&before=`, client.ts:248-257), so the page the
     * hook has loaded is decided by the hook's own queries rather than by a call counter.
     */
    function setupPagingFetchMock() {
      return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
        const url = typeof input === 'string' ? input : input.toString()
        const method = (init?.method ?? 'GET').toUpperCase()
        if (url.endsWith('/api/rooms') && method === 'GET') return jsonResponse(seededRooms)
        if (url.endsWith('/api/bots') && method === 'GET') return jsonResponse(seededBots)
        if (url.endsWith('/api/app-settings') && method === 'GET') {
          return jsonResponse({ keepAwakeEnabled: false, automationEnabled: true })
        }
        if (url.match(/\/api\/audit(\?|$)/)) return jsonResponse([])
        if (url.match(/\/api\/rooms\/[^/?]+\/automation(\?|$)/) && method === 'GET') {
          return jsonResponse({ heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0 })
        }
        if (url.match(/\/api\/rooms\/[^/?]+\/(approvals|status)(\?|$)/) && method === 'GET') {
          return jsonResponse(url.includes('/status') ? { isRunning: false } : [])
        }
        const historyCall = url.match(/\/api\/rooms\/([^/?]+)\/messages(\?|$)/)
        if (historyCall && method === 'GET') {
          const query = new URL(url, 'http://localhost').searchParams
          const limit = Number(query.get('limit') ?? TOTAL)
          const before = query.get('before')
          if (before && failOlderRequests) {
            return jsonResponse({ error: OLDER_REQUEST_FAILURE_MESSAGE }, 500)
          }
          const eligible = before ? pagedMessages.filter((m) => m.createdAt < before) : pagedMessages
          return jsonResponse(eligible.slice(Math.max(0, eligible.length - limit)))
        }
        return jsonResponse({ error: `Unhandled mock request: ${method} ${url}` }, 404)
      })
    }

    // One "Copy message" button per stored bubble and nothing else in the page (ChatMessage.tsx:303-306), which
    // is the same per-message marker e2e/perf.spec.ts counts.
    const mountedBubbles = () => screen.getAllByRole('button', { name: 'Copy message' })
    const loadOlderButton = () => screen.getByRole('button', { name: 'Load older messages' })

    /** Pages back `clicks` times, waiting for each click's fetch to settle. */
    async function pageOlder(clicks: number) {
      for (let click = 0; click < clicks; click++) {
        // After click n the hook has loaded n+1 pages; the window mounts the smaller of that and the ceiling.
        const expected = Math.min(CEILING, PAGE * (click + 2))
        fireEvent.click(loadOlderButton())
        await waitFor(() => expect(mountedBubbles()).toHaveLength(expected), { timeout: 10_000 })
      }
    }

    it('mounts the newest page on opening a room, not the whole history', async () => {
      setupPagingFetchMock()
      renderChatPage()

      await screen.findByText(labelFor(TOTAL - 1))
      expect(mountedBubbles()).toHaveLength(PAGE)
      expect(screen.queryByText(labelFor(TOTAL - PAGE - 1))).not.toBeInTheDocument()
    })

    it('stops growing at the ceiling while "load older" keeps fetching pages', async () => {
      setupPagingFetchMock()
      renderChatPage()
      await screen.findByRole('button', { name: 'Load older messages' })

      await pageOlder(1)
      expect(mountedBubbles()).toHaveLength(CEILING)
      // Further clicks keep fetching (there are older pages: hasOlder is still true) yet mount nothing new.
      await pageOlder(2)
      // Regression to the pre-#675 behaviour - mounting every page the hook loads - is what this catches.
      expect(mountedBubbles()).toHaveLength(CEILING)
    })

    it('reads the whole loaded history for a search, including messages the window released', async () => {
      setupPagingFetchMock()
      renderChatPage()
      await screen.findByRole('button', { name: 'Load older messages' })
      // 3 pages loaded, 2 mounted: the newest loaded message sits outside the window.
      await pageOlder(2)
      const outsideWindow = labelFor(TOTAL - 1)
      expect(screen.queryByText(outsideWindow)).not.toBeInTheDocument()

      fireEvent.change(screen.getByRole('searchbox', { name: 'Filter messages' }), { target: { value: outsideWindow } })

      expect(await screen.findByText(outsideWindow)).toBeInTheDocument()
    })

    it('returns to the newest page with "Jump to newest messages"', async () => {
      setupPagingFetchMock()
      renderChatPage()
      await screen.findByRole('button', { name: 'Load older messages' })
      await pageOlder(2)
      const newest = labelFor(TOTAL - 1)
      expect(screen.queryByText(newest)).not.toBeInTheDocument()

      fireEvent.click(screen.getByRole('button', { name: 'Jump to newest messages' }))

      expect(await screen.findByText(newest)).toBeInTheDocument()
      await waitFor(() =>
        expect(screen.queryByRole('button', { name: 'Jump to newest messages' })).not.toBeInTheDocument(),
      )
    })

    // A click after the last older page is fetched has nothing left to fetch, so the slide reveals already-loaded
    // history instead of a new page. This asserts the button retires itself at the top of history (start pinned
    // at 0 makes `atOldest` true) and that "Jump to newest messages" is there instead.
    it('retires "load older" at the top of history without stranding the reader away from the newest page', async () => {
      setupPagingFetchMock()
      renderChatPage()
      await screen.findByRole('button', { name: 'Load older messages' })
      // Four clicks load all five pages; the window is already pinned to the oldest loaded page.
      await pageOlder(4)
      expect(mountedBubbles()).toHaveLength(CEILING)
      expect(screen.queryByText(labelFor(TOTAL - 1))).not.toBeInTheDocument()

      // Fifth click: every older message is loaded, so the fetch returns nothing and `hasOlder` turns false.
      fireEvent.click(loadOlderButton())
      await waitFor(() =>
        expect(screen.queryByRole('button', { name: 'Load older messages' })).not.toBeInTheDocument(),
      )

      // The newest loaded messages are released but not lost: the jump control returns them.
      fireEvent.click(screen.getByRole('button', { name: 'Jump to newest messages' }))

      expect(await screen.findByText(labelFor(TOTAL - 1))).toBeInTheDocument()
      // The jump returns to the newest page at the window's tail: the full two-page window is mounted again.
      await waitFor(() => expect(mountedBubbles()).toHaveLength(CEILING))
    })

    // Issue 687: a click commits its slide before the request is made, so a failed history page used to move the
    // reading position a page into messages that never arrived. After a jump to the newest page the window is at
    // its tail, which is where that slide is visible: the mounted count stays at the ceiling either way, so only
    // the mounted *labels* tell the two behaviours apart.
    it('keeps the reading position when a "load older" fetch fails, and reveals the page on a successful retry', async () => {
      setupPagingFetchMock()
      renderChatPage()
      await screen.findByRole('button', { name: 'Load older messages' })
      await pageOlder(2)
      // Back to the tail of what is loaded: 3 pages loaded, the newest two mounted.
      fireEvent.click(screen.getByRole('button', { name: 'Jump to newest messages' }))
      await screen.findByText(labelFor(TOTAL - 1))

      failOlderRequests = true
      fireEvent.click(loadOlderButton())

      expect(await screen.findByRole('alert')).toHaveTextContent(OLDER_REQUEST_FAILURE_MESSAGE)
      // Nothing was added, so nothing may be released: the reader is still looking at the same page.
      expect(mountedBubbles()).toHaveLength(CEILING)
      expect(screen.getByText(labelFor(TOTAL - 1))).toBeInTheDocument()
      expect(screen.queryByText(labelFor(TOTAL - PAGE * 3))).not.toBeInTheDocument()

      // The affordance survives the failure, so the reader can ask for the same page again.
      expect(loadOlderButton()).toBeEnabled()
      failOlderRequests = false
      fireEvent.click(loadOlderButton())

      // The retry lands the page and the window slides one page older onto it: 4 pages loaded, still 2 mounted.
      await screen.findByText(labelFor(TOTAL - PAGE * 3))
      await waitFor(() => expect(mountedBubbles()).toHaveLength(CEILING))
    })
  })
})
