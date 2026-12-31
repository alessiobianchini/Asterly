import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, renderHook, waitFor } from '@testing-library/react'
import { describeOrchestratorStatus, useRoomChat } from './useRoomChat'
import {
  clearRoomMessages,
  fetchRoomApprovals,
  fetchRoomMessages,
  fetchRoomRunStatus,
  openRoomChatStream,
  queueRoomMessage,
  stopRoomRun,
} from '../api/client'
import type { RoomErasureResult } from '../api/client'
import type { PendingApprovalResponse } from '../types/api'

vi.mock('../api/client', async (importOriginal) => ({
  ApiError: (await importOriginal<typeof import('../api/client')>()).ApiError,
  BackendUnreachableError: (await importOriginal<typeof import('../api/client')>()).BackendUnreachableError,
  clearRoomMessages: vi.fn(),
  fetchRoomApprovals: vi.fn(),
  fetchRoomMessages: vi.fn(),
  fetchRoomRunStatus: vi.fn(),
  openRoomChatStream: vi.fn(),
  queueRoomMessage: vi.fn(),
  resolveApproval: vi.fn(),
  stopRoomRun: vi.fn(),
}))

function makeApproval(status = 'Pending'): PendingApprovalResponse {
  return {
    id: 'approval-1',
    chatRoomId: 'room-1',
    botDefinitionId: 'bot-1',
    botName: 'Deployer',
    title: 'Deploy',
    rationale: 'Ship it',
    impact: 'Production',
    status,
    comment: null,
    createdAt: '2026-11-30T10:00:00Z',
    resolvedAt: null,
  }
}

beforeEach(() => {
  vi.mocked(fetchRoomMessages).mockResolvedValue([])
  vi.mocked(fetchRoomApprovals).mockImplementation(async () => [makeApproval()])
  vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: false })
  vi.mocked(stopRoomRun).mockResolvedValue({ cancelled: true })
})

afterEach(() => {
  vi.useRealTimers()
  vi.clearAllMocks()
})

describe('useRoomChat approvals polling', () => {
  it('does not re-render when the polled list is unchanged, but picks up real changes', async () => {
    vi.useFakeTimers()
    let renders = 0
    const { result } = renderHook(() => {
      renders += 1
      return useRoomChat('room-1')
    })

    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })
    const initial = result.current.approvals
    expect(initial).toHaveLength(1)
    const rendersAfterLoad = renders

    // Same content in a brand-new array: state must keep the old reference (no re-render).
    await act(async () => {
      await vi.advanceTimersByTimeAsync(4000)
    })
    expect(fetchRoomApprovals).toHaveBeenCalledTimes(2)
    expect(result.current.approvals).toBe(initial)
    expect(renders).toBe(rendersAfterLoad)

    vi.mocked(fetchRoomApprovals).mockImplementation(async () => [makeApproval('Approved')])
    await act(async () => {
      await vi.advanceTimersByTimeAsync(4000)
    })
    expect(result.current.approvals[0].status).toBe('Approved')
  })

  it('stops polling the previous room after a room change and when no room is selected', async () => {
    vi.useFakeTimers()
    const { rerender } = renderHook(({ id }: { id: string | null }) => useRoomChat(id), {
      initialProps: { id: 'room-1' as string | null },
    })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })

    rerender({ id: 'room-2' })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })
    vi.mocked(fetchRoomApprovals).mockClear()

    await act(async () => {
      await vi.advanceTimersByTimeAsync(8000)
    })
    const polledRooms = vi.mocked(fetchRoomApprovals).mock.calls.map((c) => c[0])
    expect(polledRooms).toEqual(['room-2', 'room-2'])

    rerender({ id: null })
    vi.mocked(fetchRoomApprovals).mockClear()
    await act(async () => {
      await vi.advanceTimersByTimeAsync(8000)
    })
    expect(fetchRoomApprovals).not.toHaveBeenCalled()
  })
})

function sseResponse(events: object[]): Response {
  const encoder = new TextEncoder()
  const body = new ReadableStream<Uint8Array>({
    start(controller) {
      for (const evt of events) {
        controller.enqueue(encoder.encode(`data: ${JSON.stringify(evt)}\n\n`))
      }
      controller.close()
    },
  })
  return new Response(body)
}

describe('useRoomChat tool call status', () => {
  it('marks a tool call as failed with its error as soon as TOOL_CALL_END arrives', async () => {
    const ts = '2026-11-30T10:00:00Z'
    vi.mocked(openRoomChatStream).mockResolvedValue(
      sseResponse([
        { type: 'TEXT_MESSAGE_START', messageId: 'm1', role: 'assistant', botId: 'b1', botName: 'Dev', timestamp: ts },
        { type: 'TOOL_CALL_START', toolCallId: 'c1', toolCallName: 'explode', parentMessageId: 'm1', timestamp: ts },
        { type: 'TOOL_CALL_START', toolCallId: 'c2', toolCallName: 'list', parentMessageId: 'm1', timestamp: ts },
        { type: 'TOOL_CALL_START', toolCallId: 'c3', toolCallName: 'terminal_exec', parentMessageId: 'm1', timestamp: ts },
        { type: 'TOOL_CALL_END', toolCallId: 'c1', toolCallName: 'explode', parentMessageId: 'm1', status: 'failed', error: 'tool boom', timestamp: ts },
        { type: 'TOOL_CALL_END', toolCallId: 'c2', toolCallName: 'list', parentMessageId: 'm1', status: 'done', error: null, timestamp: ts },
        { type: 'TOOL_CALL_END', toolCallId: 'c3', toolCallName: 'terminal_exec', parentMessageId: 'm1', status: 'refused', error: 'not read-only', timestamp: ts },
      ]),
    )

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    await act(async () => {
      await result.current.sendMessage('run it')
    })

    const toolCalls = result.current.messages.find((m) => m.id === 'm1')?.toolCalls
    expect(toolCalls).toEqual([
      { id: 'c1', name: 'explode', status: 'failed', error: 'tool boom' },
      { id: 'c2', name: 'list', status: 'done', error: undefined },
      { id: 'c3', name: 'terminal_exec', status: 'refused', error: 'not read-only' },
    ])
  })
})

describe('useRoomChat tool call detail', () => {
  it('keeps the arguments and the duration sent with TOOL_CALL_END', async () => {
    const ts = '2026-11-30T10:00:00Z'
    vi.mocked(openRoomChatStream).mockResolvedValue(
      sseResponse([
        { type: 'TEXT_MESSAGE_START', messageId: 'm1', role: 'assistant', botId: 'b1', botName: 'Dev', timestamp: ts },
        { type: 'TOOL_CALL_START', toolCallId: 'c1', toolCallName: 'terminal_exec', parentMessageId: 'm1', timestamp: ts },
        {
          type: 'TOOL_CALL_END', toolCallId: 'c1', toolCallName: 'terminal_exec', parentMessageId: 'm1', status: 'done', error: null,
          arguments: '{"command":"dir"}', argumentsTruncated: true, durationMs: 1234, timestamp: ts,
        },
      ]),
    )

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())
    await act(async () => {
      await result.current.sendMessage('run it')
    })

    const [call] = result.current.messages.find((m) => m.id === 'm1')?.toolCalls ?? []
    expect(call).toMatchObject({ arguments: '{"command":"dir"}', argumentsTruncated: true, durationMs: 1234 })
  })
})

describe('useRoomChat final message content', () => {
  it('replaces the streamed text with the final content of TEXT_MESSAGE_END', async () => {
    const ts = '2026-11-30T10:00:00Z'
    vi.mocked(openRoomChatStream).mockResolvedValue(
      sseResponse([
        { type: 'TEXT_MESSAGE_START', messageId: 'm1', role: 'assistant', botId: 'b1', botName: 'Dev', timestamp: ts },
        { type: 'TEXT_MESSAGE_CONTENT', messageId: 'm1', delta: '<think>plan</think>', timestamp: ts },
        { type: 'TEXT_MESSAGE_CONTENT', messageId: 'm1', delta: 'Done.', timestamp: ts },
        { type: 'TEXT_MESSAGE_END', messageId: 'm1', botId: 'b1', botName: 'Dev', content: 'Done.', timestamp: ts },
        { type: 'TEXT_MESSAGE_START', messageId: 'm2', role: 'assistant', botId: 'b1', botName: 'Dev', timestamp: ts },
        { type: 'TEXT_MESSAGE_CONTENT', messageId: 'm2', delta: 'Older server.', timestamp: ts },
        { type: 'TEXT_MESSAGE_END', messageId: 'm2', botId: 'b1', botName: 'Dev', timestamp: ts },
      ]),
    )

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    await act(async () => {
      await result.current.sendMessage('go')
    })

    expect(result.current.messages.find((m) => m.id === 'm1')?.content).toBe('Done.')
    // Without content (older servers) the streamed text stays.
    expect(result.current.messages.find((m) => m.id === 'm2')?.content).toBe('Older server.')
  })
})

describe('useRoomChat run limits', () => {
  it('exposes the reason when a run finished on a limit and clears it on the next message', async () => {
    const ts = '2026-11-30T10:00:00Z'
    vi.mocked(openRoomChatStream)
      .mockResolvedValueOnce(
        sseResponse([
          { type: 'RUN_FINISHED', threadId: 'room-1', runId: 'r1', reason: 'Turn limit reached (6/6)', turnsCompleted: 6, limitReached: true, timestamp: ts },
        ]),
      )
      .mockResolvedValueOnce(
        sseResponse([
          { type: 'RUN_FINISHED', threadId: 'room-1', runId: 'r2', reason: 'Orchestrator finished', turnsCompleted: 1, limitReached: false, timestamp: ts },
        ]),
      )

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    await act(async () => {
      await result.current.sendMessage('go')
    })
    expect(result.current.runNotice).toBe('Turn limit reached (6/6)')

    await act(async () => {
      await result.current.sendMessage('again')
    })
    expect(result.current.runNotice).toBeNull()
  })
})

describe('useRoomChat rejected sends', () => {
  it.each([429, 400, 500])('reports a %i as not accepted, so the caller can keep the typed text', async (status) => {
    const { ApiError } = await vi.importActual<typeof import('../api/client')>('../api/client')
    vi.mocked(openRoomChatStream).mockRejectedValueOnce(new ApiError('Too many requests. Retry in 25 s.', status))
    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    let accepted: boolean | undefined
    await act(async () => {
      accepted = await result.current.sendMessage('a long prompt')
    })

    expect(accepted).toBe(false)
    expect(result.current.error).toBe('Too many requests. Retry in 25 s.')
  })

  it('reports a successful send as accepted', async () => {
    vi.mocked(openRoomChatStream).mockResolvedValueOnce(
      sseResponse([{ type: 'RUN_FINISHED', threadId: 'room-1', runId: 'r1', reason: 'done', turnsCompleted: 1, limitReached: false, timestamp: '2026-11-30T10:00:00Z' }]),
    )
    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    let accepted: boolean | undefined
    await act(async () => {
      accepted = await result.current.sendMessage('go')
    })

    expect(accepted).toBe(true)
  })
})

describe('useRoomChat stop', () => {
  it('removes the streaming "Thinking..." placeholder after Stop', async () => {
    vi.mocked(openRoomChatStream).mockImplementation(async (_roomId, _message, signal) => {
      const encoder = new TextEncoder()
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          const start = {
            type: 'TEXT_MESSAGE_START',
            messageId: 'bot-msg-1',
            role: 'assistant',
            botId: 'bot-1',
            botName: 'Deployer',
            timestamp: '2026-11-30T10:00:00Z',
          }
          controller.enqueue(encoder.encode(`data: ${JSON.stringify(start)}\n\n`))
          signal?.addEventListener('abort', () =>
            controller.error(new DOMException('The operation was aborted.', 'AbortError')),
          )
        },
      })
      return new Response(body)
    })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    act(() => {
      void result.current.sendMessage('deploy please')
    })
    await waitFor(() =>
      expect(result.current.messages.some((m) => m.id === 'bot-msg-1' && m.isStreaming)).toBe(true),
    )

    await act(async () => {
      await result.current.stopRun()
    })

    await waitFor(() => expect(result.current.isStreaming).toBe(false))
    expect(stopRoomRun).toHaveBeenCalledWith('room-1')
    expect(result.current.messages.some((m) => m.isStreaming)).toBe(false)
    expect(result.current.messages.map((m) => m.content)).toEqual(['deploy please'])
  })
})

describe('useRoomChat queued messages', () => {
  it('queues a message sent while a run streams instead of opening a second stream', async () => {
    vi.mocked(openRoomChatStream).mockImplementation(async (_roomId, _message, signal) => {
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          signal?.addEventListener('abort', () =>
            controller.error(new DOMException('The operation was aborted.', 'AbortError')),
          )
        },
      })
      return new Response(body)
    })
    vi.mocked(queueRoomMessage).mockResolvedValue({ queued: true, messageId: 'server-msg-2' })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())
    act(() => {
      void result.current.sendMessage('first')
    })
    await waitFor(() => expect(result.current.isStreaming).toBe(true))

    let accepted = false
    await act(async () => {
      accepted = await result.current.sendMessage('steer left')
    })

    expect(accepted).toBe(true)
    expect(openRoomChatStream).toHaveBeenCalledTimes(1)
    expect(queueRoomMessage).toHaveBeenCalledWith('room-1', 'steer left')
    expect(result.current.messages.find((m) => m.content === 'steer left')).toMatchObject({
      id: 'server-msg-2',
      queued: true,
    })

    await act(async () => {
      await result.current.stopRun()
    })
  })
})

describe('useRoomChat message sent just as the run ends', () => {
  it('keeps the message and renders the run the server started instead of dropping it (issue 398)', async () => {
    vi.mocked(openRoomChatStream).mockImplementation(async (_roomId, _message, signal) => {
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          signal?.addEventListener('abort', () =>
            controller.error(new DOMException('The operation was aborted.', 'AbortError')),
          )
        },
      })
      return new Response(body)
    })
    // The run closed after the client's check: the server did not queue, it opened a new run and streams it.
    vi.mocked(queueRoomMessage).mockResolvedValue({
      queued: false,
      messageId: '',
      response: sseResponse([
        { type: 'RUN_STARTED', threadId: 'room-1', runId: 'run-2', userMessageId: 'server-user-2' },
        { type: 'TEXT_MESSAGE_START', messageId: 'bot-msg-2', botId: 'bot-1', botName: 'Architect', avatarIcon: 'bot', avatarColor: '#0af', startedAt: '2026-12-10T10:00:00Z' },
        { type: 'TEXT_MESSAGE_END', messageId: 'bot-msg-2', botId: 'bot-1', botName: 'Architect', content: 'Second run reply', modelName: 'm', tokenCount: 1, endedAt: '2026-12-10T10:00:01Z' },
        { type: 'RUN_FINISHED', threadId: 'room-1', runId: 'run-2', reason: 'Orchestrator finished', turnsCompleted: 1 },
      ]),
    })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())
    act(() => {
      void result.current.sendMessage('first')
    })
    await waitFor(() => expect(result.current.isStreaming).toBe(true))

    await act(async () => {
      await result.current.sendMessage('just in time')
    })

    expect(openRoomChatStream).toHaveBeenCalledTimes(1)
    expect(result.current.messages.filter((m) => m.content === 'just in time')).toHaveLength(1)
    expect(result.current.messages.some((m) => m.content === 'Second run reply')).toBe(true)
  })
})

describe('useRoomChat undelivered queued messages', () => {
  async function startRunWithTwoQueuedMessages() {
    const streams: Array<(frame: object) => void> = []
    const closers: Array<() => void> = []
    vi.mocked(openRoomChatStream).mockImplementation(async () => {
      const encoder = new TextEncoder()
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          streams.push((frame) => controller.enqueue(encoder.encode(`data: ${JSON.stringify(frame)}\n\n`)))
          closers.push(() => controller.close())
        },
      })
      return new Response(body)
    })
    vi.mocked(queueRoomMessage)
      .mockResolvedValueOnce({ queued: true, messageId: 'q-1' })
      .mockResolvedValueOnce({ queued: true, messageId: 'q-2' })

    const hook = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())
    act(() => {
      void hook.result.current.sendMessage('first')
    })
    await waitFor(() => expect(hook.result.current.isStreaming).toBe(true))
    await act(async () => {
      await hook.result.current.sendMessage('read one')
      await hook.result.current.sendMessage('lost one')
    })
    return { ...hook, streams, closers }
  }

  it('marks only the queued messages the run never read as undelivered', async () => {
    const { result, streams, closers } = await startRunWithTwoQueuedMessages()

    await act(async () => {
      streams[0]({
        type: 'RUN_FINISHED',
        threadId: 'room-1',
        runId: 'r1',
        reason: 'Approval rejected',
        turnsCompleted: 1,
        unreadQueuedMessageIds: ['q-2'],
      })
      closers[0]()
    })

    const read = result.current.messages.find((m) => m.id === 'q-1')
    const lost = result.current.messages.find((m) => m.id === 'q-2')
    expect(read).toMatchObject({ queued: false })
    expect(read?.undelivered).toBeFalsy()
    expect(lost).toMatchObject({ queued: false, undelivered: true })
  })

  it('sends an undelivered message again as a new message and clears its warning', async () => {
    const { result, streams, closers } = await startRunWithTwoQueuedMessages()
    await act(async () => {
      streams[0]({
        type: 'RUN_ERROR',
        message: 'boom',
        threadId: 'room-1',
        unreadQueuedMessageIds: ['q-2'],
      })
      closers[0]()
    })
    await waitFor(() => expect(result.current.isStreaming).toBe(false))

    act(() => {
      void result.current.resendUndelivered('q-2')
    })

    await waitFor(() => expect(openRoomChatStream).toHaveBeenCalledTimes(2))
    expect(vi.mocked(openRoomChatStream).mock.calls[1][1]).toBe('lost one')
    expect(result.current.messages.find((m) => m.id === 'q-2')?.undelivered).toBeFalsy()

    await act(async () => {
      await result.current.stopRun()
    })
  })
})

describe('useRoomChat deferred messages', () => {
  it('holds a "queue for later" message until the run ends, then sends it as a new run', async () => {
    const streams: Array<(frame: object) => void> = []
    const closers: Array<() => void> = []
    vi.mocked(openRoomChatStream).mockImplementation(async () => {
      const encoder = new TextEncoder()
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          streams.push((frame) => controller.enqueue(encoder.encode(`data: ${JSON.stringify(frame)}\n\n`)))
          closers.push(() => controller.close())
        },
      })
      return new Response(body)
    })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())
    act(() => {
      void result.current.sendMessage('first')
    })
    await waitFor(() => expect(result.current.isStreaming).toBe(true))

    act(() => {
      result.current.queueForLater('and then this')
    })
    expect(result.current.deferredMessages.map((m) => m.content)).toEqual(['and then this'])
    expect(openRoomChatStream).toHaveBeenCalledTimes(1)
    expect(queueRoomMessage).not.toHaveBeenCalled()

    await act(async () => {
      streams[0]({ type: 'RUN_FINISHED', threadId: 'room-1', runId: 'r1', reason: 'done', turnsCompleted: 1 })
      closers[0]()
    })

    await waitFor(() => expect(openRoomChatStream).toHaveBeenCalledTimes(2))
    expect(vi.mocked(openRoomChatStream).mock.calls[1][1]).toBe('and then this')
    expect(result.current.deferredMessages).toEqual([])

    await act(async () => {
      await result.current.stopRun()
    })
  })

  it('drops a deferred message when it is cancelled', async () => {
    vi.mocked(openRoomChatStream).mockImplementation(async (_r, _m, signal) => {
      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          signal?.addEventListener('abort', () => controller.error(new DOMException('aborted', 'AbortError')))
        },
      })
      return new Response(body)
    })
    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())
    act(() => {
      void result.current.sendMessage('first')
    })
    await waitFor(() => expect(result.current.isStreaming).toBe(true))
    act(() => {
      result.current.queueForLater('never mind')
    })
    act(() => {
      result.current.cancelDeferred(result.current.deferredMessages[0].id)
    })
    expect(result.current.deferredMessages).toEqual([])
    await act(async () => {
      await result.current.stopRun()
    })
  })
})

describe('useRoomChat resilience', () => {
  const serverMessage = {
    id: 'server-1',
    chatRoomId: 'room-1',
    role: 'assistant',
    botDefinitionId: 'bot-1',
    senderName: 'Dev',
    content: 'Saved on the server.',
    createdAt: '2026-11-30T10:00:00Z',
  }

  it('reports a busy room and lets the user explicitly replace the active run', async () => {
    const { ApiError } = await vi.importActual<typeof import('../api/client')>('../api/client')
    vi.mocked(openRoomChatStream)
      .mockRejectedValueOnce(new ApiError('Room is busy: a run is already in progress (possibly in another tab).', 409))
      .mockResolvedValueOnce(
        sseResponse([
          { type: 'RUN_FINISHED', threadId: 'room-1', runId: 'r1', reason: 'Orchestrator finished', turnsCompleted: 1, limitReached: false, timestamp: '2026-11-30T10:00:00Z' },
        ]),
      )

    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    await act(async () => {
      await result.current.sendMessage('from tab 2')
    })
    expect(result.current.roomBusy).toBe(true)
    expect(result.current.error).toContain('Room is busy')
    expect(result.current.messages).toEqual([])
    expect(openRoomChatStream).toHaveBeenLastCalledWith('room-1', 'from tab 2', expect.anything(), false)

    await act(async () => {
      await result.current.replaceRun()
    })
    expect(openRoomChatStream).toHaveBeenLastCalledWith('room-1', 'from tab 2', expect.anything(), true)
    expect(result.current.roomBusy).toBe(false)
    expect(result.current.error).toBeNull()
  })

  it('shows a reconnecting state when the backend drops mid-run and reloads messages and approvals when it is back', async () => {
    vi.useFakeTimers()
    const { BackendUnreachableError } = await vi.importActual<typeof import('../api/client')>('../api/client')
    vi.mocked(openRoomChatStream).mockImplementation(async () => {
      const encoder = new TextEncoder()
      const start = { type: 'TEXT_MESSAGE_START', messageId: 'm1', role: 'assistant', botId: 'bot-1', botName: 'Dev', timestamp: '2026-11-30T10:00:00Z' }
      return new Response(
        new ReadableStream<Uint8Array>({
          start(controller) {
            controller.enqueue(encoder.encode(`data: ${JSON.stringify(start)}\n\n`))
            controller.error(new TypeError('network error'))
          },
        }),
      )
    })
    vi.mocked(fetchRoomRunStatus)
      .mockResolvedValueOnce({ isRunning: false })
      .mockRejectedValueOnce(new BackendUnreachableError())
      .mockResolvedValue({ isRunning: false })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })

    await act(async () => {
      await result.current.sendMessage('go')
    })
    expect(result.current.connectionLost).toBe(true)
    expect(result.current.error).toContain('Lost connection to the Asterly backend')
    expect(result.current.isStreaming).toBe(false)

    // Still down at the first check.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(result.current.connectionLost).toBe(true)

    // Back: messages and approvals are reloaded from the server.
    vi.mocked(fetchRoomMessages).mockResolvedValue([serverMessage])
    const approvalCalls = vi.mocked(fetchRoomApprovals).mock.calls.length
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(result.current.connectionLost).toBe(false)
    expect(result.current.error).toBeNull()
    expect(result.current.messages.map((m) => m.content)).toEqual(['Saved on the server.'])
    expect(vi.mocked(fetchRoomApprovals).mock.calls.length).toBeGreaterThan(approvalCalls)
  })

  it('does not show the room just opened as running when the stream of the previous room is cut (issue 1037)', async () => {
    let controller!: ReadableStreamDefaultController<Uint8Array>
    vi.mocked(openRoomChatStream).mockResolvedValue(
      new Response(new ReadableStream<Uint8Array>({ start(c) { controller = c } })),
    )
    const { result, rerender } = renderHook(({ room }) => useRoomChat(room), { initialProps: { room: 'room-1' } })
    await waitFor(() => expect(fetchRoomMessages).toHaveBeenCalled())

    let sending!: Promise<unknown>
    act(() => {
      sending = result.current.sendMessage('go')
    })
    await waitFor(() => expect(openRoomChatStream).toHaveBeenCalled())
    rerender({ room: 'room-2' })
    await waitFor(() => expect(vi.mocked(fetchRoomMessages).mock.calls.some(([room]) => room === 'room-2')).toBe(true))
    await act(async () => {
      controller.close()
      await sending
    })

    expect(result.current.isStreaming).toBe(false)
    expect(result.current.connectionLost).toBe(false)
  })

  it('reattaches to a run in progress after a reload: shows the active agent and its partial output', async () => {
    vi.useFakeTimers()
    const activeTurn = {
      messageId: 'live-1',
      botId: 'bot-1',
      botName: 'Architect',
      avatarIcon: 'bot',
      avatarColor: '#0af',
      content: 'Plan so far',
      toolCalls: [{ id: 'c1', name: 'terminal_exec', status: 'running' }],
      startedAt: '2026-12-05T10:00:00Z',
    }
    vi.mocked(fetchRoomMessages).mockResolvedValue([serverMessage])
    vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: true, activeTurn })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })

    const live = result.current.messages.find((m) => m.id === 'live-1')
    expect(live).toMatchObject({ senderName: 'Architect', content: 'Plan so far', isStreaming: true })
    expect(live?.toolCalls).toEqual([{ id: 'c1', name: 'terminal_exec', status: 'running' }])
    expect(result.current.agentActivities).toEqual([
      expect.objectContaining({ botName: 'Architect', state: 'tool_running', currentToolName: 'terminal_exec', messageId: 'live-1' }),
    ])
    expect(result.current.orchestratorStatus).toContain('Architect')

    // The next poll refreshes the partial output; once the run ends the live message is replaced by the saved one.
    vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: true, activeTurn: { ...activeTurn, content: 'Plan so far, and more', toolCalls: [] } })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(result.current.messages.find((m) => m.id === 'live-1')?.content).toBe('Plan so far, and more')

    vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: false })
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(result.current.messages.some((m) => m.id === 'live-1')).toBe(false)
    expect(result.current.agentActivities).toEqual([])
  })

  it('keeps a live run visible when the initial run-status probe fails, and reloads its reply when the backend answers (issue 566)', async () => {
    vi.useFakeTimers()
    // History without the reply: only the recovery poll can bring it in.
    vi.mocked(fetchRoomMessages).mockResolvedValue([])
    vi.mocked(fetchRoomRunStatus)
      .mockRejectedValueOnce(new Error('run status unavailable'))
      .mockResolvedValue({ isRunning: false })

    const { result } = renderHook(() => useRoomChat('room-1'))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })

    // A failed probe must not read as "no run in progress": the room stays in the reconnecting state.
    expect(result.current.connectionLost).toBe(true)
    expect(result.current.messages).toEqual([])

    // The poll then finds the finished run and reloads the history, so its reply reaches the user with no manual reload.
    vi.mocked(fetchRoomMessages).mockResolvedValue([serverMessage])
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(result.current.connectionLost).toBe(false)
    expect(result.current.error).toBeNull()
    expect(result.current.messages.map((m) => m.content)).toEqual(['Saved on the server.'])
  })

  it('does not refetch the history on every poll while the same turn is still running', async () => {
    vi.useFakeTimers()
    const turn = (messageId: string) => ({
      messageId, botId: 'bot-1', botName: 'Architect', avatarIcon: 'bot', avatarColor: '#0af',
      content: 'working', toolCalls: [], startedAt: '2026-12-05T10:00:00Z',
    })
    vi.mocked(fetchRoomMessages).mockResolvedValue([serverMessage])
    vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: true, activeTurn: turn('live-1') })

    renderHook(() => useRoomChat('room-1'))
    await act(async () => { await vi.advanceTimersByTimeAsync(0) })
    const afterLoad = vi.mocked(fetchRoomMessages).mock.calls.length

    await act(async () => { await vi.advanceTimersByTimeAsync(9000) })
    expect(vi.mocked(fetchRoomMessages).mock.calls.length).toBe(afterLoad)

    // A new turn means the previous one was saved: the history is fetched again.
    vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: true, activeTurn: turn('live-2') })
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
    expect(vi.mocked(fetchRoomMessages).mock.calls.length).toBe(afterLoad + 1)

    // And so is the run ending.
    vi.mocked(fetchRoomRunStatus).mockResolvedValue({ isRunning: false })
    await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
    expect(vi.mocked(fetchRoomMessages).mock.calls.length).toBe(afterLoad + 2)
  })

  it('retries loading the room while the backend is down at startup', async () => {
    vi.useFakeTimers()
    const { BackendUnreachableError } = await vi.importActual<typeof import('../api/client')>('../api/client')
    vi.mocked(fetchRoomMessages).mockRejectedValueOnce(new BackendUnreachableError())

    const { result } = renderHook(() => useRoomChat('room-1'))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })
    expect(result.current.connectionLost).toBe(true)
    expect(result.current.error).toContain('Cannot reach the Asterly backend')

    vi.mocked(fetchRoomMessages).mockResolvedValue([serverMessage])
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000)
    })
    expect(result.current.connectionLost).toBe(false)
    expect(result.current.error).toBeNull()
    expect(result.current.messages.map((m) => m.content)).toEqual(['Saved on the server.'])
  })
})

describe('useRoomChat history paging', () => {
  const at = (i: number) => new Date(Date.UTC(2026, 11, 1, 10, i)).toISOString()
  const message = (i: number) => ({
    id: `m${i}`, chatRoomId: 'room-1', role: 'user', botDefinitionId: null, senderName: 'u',
    content: `m${i}`, toolCallsJson: '[]', createdAt: at(i),
  })
  const range = (from: number, to: number) => Array.from({ length: to - from }, (_, k) => message(from + k))

  it('loads the newest page, offers older messages and prepends them without duplicates', async () => {
    vi.mocked(fetchRoomMessages).mockImplementation(async (_room, _signal, page) =>
      page?.before ? range(0, 100) : range(100, 300),
    )
    const { result } = renderHook(() => useRoomChat('room-1'))

    await waitFor(() => expect(result.current.messages).toHaveLength(200))
    expect(fetchRoomMessages).toHaveBeenCalledWith('room-1', expect.anything(), { limit: 200 })
    expect(result.current.hasOlder).toBe(true)

    await act(async () => { await result.current.loadOlder() })

    expect(fetchRoomMessages).toHaveBeenLastCalledWith('room-1', undefined, { limit: 200, before: at(100) })
    expect(result.current.messages).toHaveLength(300)
    expect(result.current.messages[0].id).toBe('m0')
    expect(result.current.hasOlder).toBe(false)
  })

  it('has no older messages when the first page is short', async () => {
    vi.mocked(fetchRoomMessages).mockResolvedValue(range(0, 5))
    const { result } = renderHook(() => useRoomChat('room-1'))

    await waitFor(() => expect(result.current.messages).toHaveLength(5))
    expect(result.current.hasOlder).toBe(false)
  })
})

// Issue 1071: a clear that could not erase every backup copy must hand the kept count back to the
// page that renders the warning, and must never let the erasure block clearing the messages.
describe('useRoomChat clearMessages', () => {
  const kept = {
    id: 'kept-1',
    chatRoomId: 'room-1',
    role: 'assistant',
    botDefinitionId: 'bot-1',
    senderName: 'Dev',
    content: 'Still on the server.',
    createdAt: '2026-11-30T10:00:00Z',
  }

  it('hands back what the server could not erase and still clears the transcript', async () => {
    vi.mocked(fetchRoomMessages).mockResolvedValue([kept])
    vi.mocked(clearRoomMessages).mockResolvedValue({ backupCopiesKept: 3 })
    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(result.current.messages.length).toBeGreaterThan(0))

    let erasure: RoomErasureResult | undefined
    await act(async () => {
      erasure = await result.current.clearMessages()
    })

    expect(erasure).toEqual({ backupCopiesKept: 3 })
    expect(result.current.messages).toEqual([])
  })

  it('returns undefined for the normal 204 answer, meaning nothing was kept', async () => {
    vi.mocked(fetchRoomMessages).mockResolvedValue([kept])
    vi.mocked(clearRoomMessages).mockResolvedValue(undefined)
    const { result } = renderHook(() => useRoomChat('room-1'))
    await waitFor(() => expect(result.current.messages.length).toBeGreaterThan(0))

    let erasure: RoomErasureResult | undefined
    await act(async () => {
      erasure = await result.current.clearMessages()
    })

    expect(erasure).toBeUndefined()
    expect(result.current.messages).toEqual([])
  })

  it('does nothing without a room', async () => {
    const { result } = renderHook(() => useRoomChat(null))
    await act(async () => {
      expect(await result.current.clearMessages()).toBeUndefined()
    })
    expect(clearRoomMessages).not.toHaveBeenCalled()
  })
})

describe('describeOrchestratorStatus', () => {
  it('words a retry for people, without the machine prefix', () => {
    expect(describeOrchestratorStatus('retrying', "LLM endpoint 'gw' is unreachable (attempt 2 of 5)")).toBe(
      "Reconnecting: LLM endpoint 'gw' is unreachable (attempt 2 of 5)",
    )
  })

  it('shows the detail alone, or a readable status when there is none', () => {
    expect(describeOrchestratorStatus('waiting_approval', 'Waiting for approval for Dev...')).toBe(
      'Waiting for approval for Dev...',
    )
    expect(describeOrchestratorStatus('selecting_speaker', null)).toBe('selecting speaker')
    expect(describeOrchestratorStatus('selecting', undefined)).toBe('selecting')
  })
})
