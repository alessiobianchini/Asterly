import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { ChatPage } from './ChatPage'
import type { PendingApprovalResponse } from '../types/api'

const ROOM_ID = '11111111-1111-1111-1111-111111111111'
const BOT_RESEARCHER_ID = '22222222-2222-2222-2222-222222222222'
const BOT_CRITIC_ID = '33333333-3333-3333-3333-333333333333'
const APPROVAL_ID = '44444444-4444-4444-4444-444444444444'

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
  onResolve?: (url: string, init?: RequestInit) => void
  onChat?: (url: string, init?: RequestInit) => Response
}) {
  let currentApprovals: PendingApprovalResponse[] = (overrides?.approvals ?? seededApprovals).map((a) => ({ ...a }))
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = typeof input === 'string' ? input : input.toString()
    const method = (init?.method ?? 'GET').toUpperCase()

    if (url.endsWith('/api/rooms') && method === 'GET') {
      return jsonResponse(seededRooms)
    }
    if (url.endsWith('/api/bots') && method === 'GET') {
      return jsonResponse(seededBots)
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/messages`) && method === 'GET') {
      return jsonResponse(seededMessages)
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/approvals`) && method === 'GET') {
      return jsonResponse(currentApprovals)
    }
    if (url.includes(`/api/rooms/${ROOM_ID}/status`) && method === 'GET') {
      return jsonResponse({ isRunning: false })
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

    return jsonResponse({ error: `Unhandled mock request: ${method} ${url}` }, 404)
  })
}

function renderChatPage() {
  return render(
    <MemoryRouter>
      <ChatPage />
    </MemoryRouter>,
  )
}

describe('ChatPage', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders seeded rooms and persisted messages', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    expect(await screen.findByRole('button', { name: /#generale/i })).toBeInTheDocument()
    expect(await screen.findByText('Hello team, please review our release plan.')).toBeInTheDocument()
    expect(await screen.findByText('I checked the checklist and all prerequisites are ready.')).toBeInTheDocument()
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

  it('streams AG-UI bot responses when sending a message', async () => {
    setupDefaultFetchMock({ approvals: [] })
    renderChatPage()

    const input = await screen.findByPlaceholderText(/message #generale/i)
    fireEvent.change(input, { target: { value: 'Please summarize the status' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText('Please summarize the status')).toBeInTheDocument()
    expect(await screen.findByText('Streamed reply from Researcher.')).toBeInTheDocument()
  })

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

  it('displays an error banner instead of rejecting when room creation fails', async () => {
    const spy = setupDefaultFetchMock({ approvals: [] })
    const origImpl = spy.getMockImplementation()!
    spy.mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.endsWith('/api/rooms') && method === 'POST') {
        return jsonResponse({ error: 'Room creation failed on server.' }, 500)
      }
      return origImpl(input, init)
    })

    renderChatPage()

    const newBtn = await screen.findByRole('button', { name: /new/i })
    fireEvent.click(newBtn)

    const roomInput = screen.getByPlaceholderText('#room-name')
    fireEvent.change(roomInput, { target: { value: '#ops' } })
    fireEvent.click(screen.getByRole('button', { name: /^add$/i }))

    expect(await screen.findByText('Room creation failed on server.')).toBeInTheDocument()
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
    fireEvent.change(input, { target: { value: 'Check docs' } })
    fireEvent.keyDown(input, { key: 'Enter', code: 'Enter' })

    expect(await screen.findByText('Used web_search')).toBeInTheDocument()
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

    const statusBar = await screen.findByRole('status', { name: /active agents/i })
    expect(statusBar).toHaveTextContent('Researcher')
    expect(statusBar).toHaveTextContent('Thinking...')

    pushEvent({
      type: 'TOOL_CALL_START',
      toolCallId: 'tc-live-1',
      toolCallName: 'web_search',
      parentMessageId: 'msg-live-1',
      timestamp: '2026-11-27T10:20:02Z',
    })

    await waitFor(() => {
      expect(screen.getByRole('status', { name: /active agents/i })).toHaveTextContent(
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
      expect(screen.queryByRole('status', { name: /active agents/i })).not.toBeInTheDocument()
    })
  })

  it('toggles room-level plugins in the RoomSidebar', async () => {
    const spy = setupDefaultFetchMock({ approvals: [] })
    const origImpl = spy.getMockImplementation()!
    const pluginId = '77777777-7777-7777-7777-777777777777'
    let capturedPluginIds: string[] = []

    spy.mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.endsWith('/api/plugins') && method === 'GET') {
        return jsonResponse([
          {
            id: pluginId,
            name: 'local-fs',
            kind: 'MCP',
            endpointOrCommand: 'npx @modelcontextprotocol/server-filesystem D:/workspace',
            isEnabled: true,
            configJson: '{}',
            createdAt: '2026-11-27T10:00:00Z',
          },
        ])
      }
      if (url.endsWith(`/api/rooms/${ROOM_ID}/plugins`) && method === 'PUT') {
        const body = JSON.parse(String(init?.body)) as { pluginIds: string[] }
        capturedPluginIds = body.pluginIds
        return jsonResponse({
          ...seededRooms[0],
          pluginBindingsJson: JSON.stringify(body.pluginIds),
        })
      }
      return origImpl(input, init)
    })

    renderChatPage()

    const checkbox = await screen.findByRole('checkbox', { name: /toggle room plugin local-fs/i })
    expect(checkbox).not.toBeChecked()

    fireEvent.click(checkbox)

    await waitFor(() => {
      expect(capturedPluginIds).toEqual([pluginId])
    })
    expect(checkbox).toBeChecked()
  })
})
