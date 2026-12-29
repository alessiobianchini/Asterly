import { useCallback, useEffect, useRef, useState } from 'react'
import {
  ApiError,
  BackendUnreachableError,
  clearRoomMessages,
  deleteQueuedMessage as deleteQueuedMessageApi,
  editQueuedMessage as editQueuedMessageApi,
  fetchRoomApprovals,
  fetchRoomMessages,
  fetchRoomRunStatus,
  openRoomChatStream,
  queueRoomMessage,
  resolveApproval,
  stopRoomRun,
} from '../api/client'
import type { ActiveTurn, QueuedMessageConflictReason, RoomRunStatus } from '../api/client'
import type {
  AguiEvent,
  ChatMessageResponse,
  ChatMessageToolCall,
  PendingApprovalResponse,
} from '../types/api'

function parseToolCallsJson(raw?: string): ChatMessageToolCall[] | undefined {
  if (!raw || raw === '[]') return undefined
  try {
    const parsed = JSON.parse(raw)
    if (!Array.isArray(parsed) || parsed.length === 0) return undefined
    return parsed.filter(
      (x): x is ChatMessageToolCall =>
        Boolean(x && typeof x.id === 'string' && typeof x.name === 'string'),
    )
  } catch {
    return undefined
  }
}

const CONNECTION_LOST_MESSAGE = 'Lost connection to the Asterly backend. Reconnecting...'
const RECOVERY_POLL_MS = 3000

/** Bubbles per history page: the initial load, and every "load older" click. */
export const MESSAGE_PAGE_SIZE = 200

/**
 * A refetch returns only the newest page. When it is a full page the history may be longer, so the older messages
 * already loaded are kept; a short page is the whole history and replaces everything (e.g. after a clear).
 */
function mergeLatestPage(
  previous: ChatMessageResponse[],
  latest: ChatMessageResponse[],
): ChatMessageResponse[] {
  if (latest.length < MESSAGE_PAGE_SIZE) return latest
  const oldest = Date.parse(latest[0].createdAt)
  return [...previous.filter((m) => Date.parse(m.createdAt) < oldest), ...latest]
}

/**
 * When a run ends, its queued messages stop waiting. The server lists the ones it never read: those are shown as not
 * delivered (issue 392) instead of looking answered.
 */
function settleQueued(messages: ChatMessageResponse[], unreadIds: string[] = []): ChatMessageResponse[] {
  if (!messages.some((m) => m.queued)) return messages
  return messages.map((m) => (m.queued ? { ...m, queued: false, undelivered: unreadIds.includes(m.id) } : m))
}

function toViewMessages(list: ChatMessageResponse[]): ChatMessageResponse[] {
  return list.map((m) => ({ ...m, toolCalls: m.toolCalls ?? parseToolCallsJson(m.toolCallsJson) }))
}

export interface AgentActivity {
  botId: string
  botName: string
  avatarIcon?: string
  avatarColor?: string
  state: 'thinking' | 'responding' | 'tool_running' | 'waiting_approval' | 'done'
  currentToolName?: string
  messageId?: string
}

export interface UseRoomChatResult {
  messages: ChatMessageResponse[]
  /** True while the server has messages older than the ones loaded. */
  hasOlder: boolean
  isLoadingOlder: boolean
  /** Fetches one page of older history; resolves true only when that request added messages to `messages`. */
  loadOlder: () => Promise<boolean>
  approvals: PendingApprovalResponse[]
  isLoading: boolean
  isStreaming: boolean
  orchestratorStatus: string | null
  agentActivities: AgentActivity[]
  error: string | null
  /** Explicit reason when the last run stopped on a turn/token limit. */
  runNotice: string | null
  turboEscalation: { approvalId: string; reason: string } | null
  /** True after the server refused a message because another run (e.g. another tab) is active in this room. */
  roomBusy: boolean
  /** True while the backend cannot be reached; the hook keeps retrying and reloads the room when it is back. */
  connectionLost: boolean
  /** Resolves to false when nothing was sent or the server refused it (429, 400, 500...), so the caller can restore the text. */
  sendMessage: (content: string, replaceActiveRun?: boolean) => Promise<boolean>
  /** Messages held back with "queue for later": each is sent as a new run once the current one has ended. */
  deferredMessages: DeferredMessage[]
  queueForLater: (content: string) => void
  cancelDeferred: (id: string) => void
  /** Rewrites a still-queued message; null when it took effect, else the server's reason (issue 553). */
  editQueuedUserMessage: (id: string, content: string, expectedContent: string) => Promise<string | null>
  /** Drops a still-queued message before the run reads it; same result contract as editQueuedUserMessage. */
  removeQueuedUserMessage: (id: string) => Promise<string | null>
  /** Sends a message the run ended without reading again, as a new message, and clears its warning. */
  resendUndelivered: (id: string) => Promise<void>
  /** Re-sends the message refused as "room busy", explicitly replacing (cancelling) the active run. */
  replaceRun: () => Promise<void>
  stopRun: () => Promise<void>
  resolveApprovalItem: (
    approvalId: string,
    approved: boolean,
    comment: string | null,
  ) => Promise<void>
  /**
   * Deletes the room's messages, approvals and derived memory. `backupCopyNames` is the
   * snapshot from the confirmation dialog (#598): only those copies are removed, and
   * omitting it keeps every backup, which is the default.
   */
  clearMessages: (backupCopyNames?: string[]) => Promise<void>
}

export interface DeferredMessage {
  id: string
  roomId: string
  content: string
}

/** Status pill text for people: the server's detail is already a sentence, so the internal status code is not shown. */
export function describeOrchestratorStatus(status: string, detail?: string | null): string {
  if (status === 'retrying') return detail ? `Reconnecting: ${detail}` : 'Reconnecting'
  return detail || status.replaceAll('_', ' ')
}

export function useRoomChat(roomId: string | null): UseRoomChatResult {
  const [messages, setMessages] = useState<ChatMessageResponse[]>([])
  const [hasOlder, setHasOlder] = useState(false)
  const followedTurnRef = useRef<string | null>(null)
  const [isLoadingOlder, setIsLoadingOlder] = useState(false)
  const [approvals, setApprovals] = useState<PendingApprovalResponse[]>([])
  const [isLoading, setIsLoading] = useState(false)
  const [isStreaming, setIsStreaming] = useState(false)
  const [orchestratorStatus, setOrchestratorStatus] = useState<string | null>(null)
  const [agentActivities, setAgentActivities] = useState<AgentActivity[]>([])
  const [error, setError] = useState<string | null>(null)
  const [runNotice, setRunNotice] = useState<string | null>(null)
  const [turboEscalation, setTurboEscalation] = useState<{ approvalId: string; reason: string } | null>(null)
  const [roomBusy, setRoomBusy] = useState(false)
  // 'reconnecting': backend unreachable; 'following': backend back but a run we lost the stream of is still active.
  const [streamEnds, setStreamEnds] = useState(0)
  const [recovery, setRecovery] = useState<'reconnecting' | 'following' | null>(null)
  const busyContentRef = useRef<string | null>(null)
  const activeRoomIdRef = useRef<string | null>(roomId)
  const historyAbortRef = useRef<AbortController | null>(null)
  const streamAbortRef = useRef<AbortController | null>(null)

  // Shows the turn that is streaming on the server (agent chip + partial output). Used when this client did not
  // start the stream itself: after a reload or when opening a room whose run is still going.
  const showActiveTurn = useCallback((targetRoomId: string, turn: ActiveTurn | null | undefined) => {
    if (!turn) {
      setAgentActivities([])
      return
    }
    const runningTool = turn.toolCalls.find((t) => t.status === 'running')
    const state: AgentActivity['state'] = runningTool ? 'tool_running' : turn.content ? 'responding' : 'thinking'
    setAgentActivities([
      {
        botId: turn.botId,
        botName: turn.botName,
        avatarIcon: turn.avatarIcon,
        avatarColor: turn.avatarColor,
        state,
        currentToolName: runningTool?.name,
        messageId: turn.messageId,
      },
    ])
    setOrchestratorStatus(
      runningTool ? `${turn.botName} is running ${runningTool.name}...` : `${turn.botName} is ${state === 'responding' ? 'responding' : 'thinking'}...`,
    )
    setMessages((prev) => [
      ...prev.filter((m) => m.id !== turn.messageId),
      {
        id: turn.messageId,
        chatRoomId: targetRoomId,
        role: 'assistant',
        botDefinitionId: turn.botId,
        senderName: turn.botName,
        content: turn.content,
        createdAt: turn.startedAt,
        avatarIcon: turn.avatarIcon,
        avatarColor: turn.avatarColor,
        isStreaming: true,
        toolCalls: turn.toolCalls.map((t) => ({
          id: t.id,
          name: t.name,
          status: t.status === 'running' ? 'running' : t.status === 'failed' ? 'failed' : 'done',
        })),
      },
    ])
  }, [])

  useEffect(() => {
    activeRoomIdRef.current = roomId
    if (!roomId) {
      historyAbortRef.current?.abort()
      historyAbortRef.current = null
      streamAbortRef.current?.abort()
      streamAbortRef.current = null
      Promise.resolve().then(() => {
        if (activeRoomIdRef.current !== null) return
        setMessages([])
        setHasOlder(false)
        setApprovals([])
        setIsLoading(false)
        setIsStreaming(false)
        setOrchestratorStatus(null)
        setAgentActivities([])
        setError(null)
        setRunNotice(null)
        setTurboEscalation(null)
        setRoomBusy(false)
        setRecovery(null)
      })
      return
    }

    const targetRoomId = roomId
    let cancelled = false
    const controller = new AbortController()
    historyAbortRef.current = controller

    Promise.resolve()
      .then(() => {
        if (cancelled || activeRoomIdRef.current !== targetRoomId) return
        setIsLoading(true)
        setIsStreaming(false)
        setOrchestratorStatus(null)
        setAgentActivities([])
        setError(null)
        setRunNotice(null)
        setTurboEscalation(null)
        setRoomBusy(false)
        setRecovery(null)
        return Promise.all([
          fetchRoomMessages(targetRoomId, controller.signal, { limit: MESSAGE_PAGE_SIZE }),
          fetchRoomApprovals(targetRoomId, undefined, controller.signal),
          // A failed probe is not an answer: null means "status unknown" so the history still loads, while a real
          // answer passes through. Reporting { isRunning: false } here hid a live run and dropped its announcement (#566).
          fetchRoomRunStatus(targetRoomId).then(
            (status): RoomRunStatus | null => status,
            () => null,
          ),
        ])
      })
      .then((result) => {
        if (cancelled || activeRoomIdRef.current !== targetRoomId || !result) return
        const [loadedMessages, loadedApprovals, statusResult] = result
        const runStatus = statusResult ?? { isRunning: false }
        setMessages(toViewMessages(loadedMessages))
        setHasOlder(loadedMessages.length >= MESSAGE_PAGE_SIZE)
        followedTurnRef.current = runStatus.isRunning ? runStatus.activeTurn?.messageId ?? null : null
        setApprovals(loadedApprovals)
        if (runStatus.isRunning) {
          setRecovery('following')
          setOrchestratorStatus('A run is still in progress on the server; refreshing...')
          showActiveTurn(targetRoomId, runStatus.activeTurn)
        } else if (statusResult === null) {
          // Unknown, not "idle": start the recovery poll so a run that is actually live is still followed and
          // announced once the backend answers, instead of the room sitting looking finished until a reload (#566).
          setRecovery('reconnecting')
          setError(CONNECTION_LOST_MESSAGE)
        }
      })
      .catch((err: unknown) => {
        if (cancelled || activeRoomIdRef.current !== targetRoomId) return
        setError(err instanceof Error ? err.message : 'Failed to load room history.')
        if (err instanceof BackendUnreachableError) {
          setRecovery('reconnecting')
        }
      })
      .finally(() => {
        if (!cancelled && activeRoomIdRef.current === targetRoomId) {
          setIsLoading(false)
        }
      })

    return () => {
      cancelled = true
      controller.abort()
      if (historyAbortRef.current === controller) {
        historyAbortRef.current = null
      }
      streamAbortRef.current?.abort()
      streamAbortRef.current = null
    }
  }, [roomId, showActiveTurn])

  const approvalsRef = useRef(approvals)
  useEffect(() => {
    approvalsRef.current = approvals
  }, [approvals])

  // Keep approvals fresh (e.g. new request raised from another tab or after a reload).
  useEffect(() => {
    if (!roomId) return
    const targetRoomId = roomId
    const sig = (list: PendingApprovalResponse[]) => list.map((a) => `${a.id}:${a.status}`).join('|')
    const timer = setInterval(() => {
      fetchRoomApprovals(targetRoomId)
        .then((latest) => {
          if (activeRoomIdRef.current !== targetRoomId) return
          // Compare before setState so an unchanged list causes no render at all.
          if (sig(approvalsRef.current) === sig(latest)) return
          setApprovals(latest)
        })
        .catch(() => {})
    }, 4000)
    return () => clearInterval(timer)
  }, [roomId])

  // Backend unreachable or live stream lost: poll until it answers, then reload messages and approvals from the
  // server (the source of truth); keep refreshing while a run we no longer stream is still active there.
  useEffect(() => {
    if (!recovery || !roomId) return
    const targetRoomId = roomId
    const timer = setInterval(() => {
      Promise.all([fetchRoomRunStatus(targetRoomId), fetchRoomApprovals(targetRoomId)])
        .then(async ([status, loadedApprovals]) => {
          if (activeRoomIdRef.current !== targetRoomId) return
          // The history only changes when a turn is saved. While the same turn keeps running, status and approvals are
          // enough; fetch it again when the turn changes, the run ends, or the backend was unreachable (#305).
          const turnId = status.isRunning ? status.activeTurn?.messageId ?? null : null
          if (recovery === 'reconnecting' || !status.isRunning || turnId === null || turnId !== followedTurnRef.current) {
            const loadedMessages = await fetchRoomMessages(targetRoomId, undefined, { limit: MESSAGE_PAGE_SIZE })
            if (activeRoomIdRef.current !== targetRoomId) return
            followedTurnRef.current = turnId
            setMessages((prev) => mergeLatestPage(prev, toViewMessages(loadedMessages)))
            setHasOlder((prev) => prev && loadedMessages.length >= MESSAGE_PAGE_SIZE)
          }
          setApprovals(loadedApprovals)
          setError(null)
          if (status.isRunning) {
            setRecovery('following')
            setOrchestratorStatus('A run is still in progress on the server; refreshing...')
            showActiveTurn(targetRoomId, status.activeTurn)
          } else {
            followedTurnRef.current = null
            setRecovery(null)
            setOrchestratorStatus(null)
            setAgentActivities([])
          }
        })
        .catch(() => {
          if (activeRoomIdRef.current !== targetRoomId) return
          setRecovery('reconnecting')
          setError(CONNECTION_LOST_MESSAGE)
        })
    }, RECOVERY_POLL_MS)
    return () => clearInterval(timer)
  }, [recovery, roomId, showActiveTurn])

  const handleAguiEvent = useCallback((event: AguiEvent, targetRoomId: string) => {
    if (activeRoomIdRef.current !== targetRoomId) {
      return
    }

    switch (event.type) {
      case 'RUN_STARTED':
        setOrchestratorStatus('Starting turn...')
        setAgentActivities([])
        break

      case 'TEXT_MESSAGE_START':
        // The next turn has started, so messages queued during the previous one are in its context now.
        setMessages((prev) => (prev.some((m) => m.queued) ? prev.map((m) => (m.queued ? { ...m, queued: false } : m)) : prev))
        setOrchestratorStatus(`${event.botName} is thinking...`)
        setAgentActivities((prev) => {
          const updatedPrev = prev.map((a) =>
            a.botId !== event.botId && a.state !== 'waiting_approval'
              ? { ...a, state: 'done' as const, currentToolName: undefined }
              : a,
          )
          const existingIdx = updatedPrev.findIndex((a) => a.botId === event.botId)
          const nextItem: AgentActivity = {
            botId: event.botId,
            botName: event.botName,
            avatarIcon: event.avatarIcon,
            avatarColor: event.avatarColor,
            state: 'thinking',
            messageId: event.messageId,
          }
          if (existingIdx >= 0) {
            return updatedPrev.map((a, i) => (i === existingIdx ? nextItem : a))
          }
          return [...updatedPrev, nextItem]
        })
        setMessages((prev) => {
          if (prev.some((m) => m.id === event.messageId)) {
            return prev
          }
          return [
            ...prev,
            {
              id: event.messageId,
              chatRoomId: targetRoomId,
              role: 'assistant',
              botDefinitionId: event.botId,
              senderName: event.botName,
              content: '',
              createdAt: event.timestamp,
              avatarIcon: event.avatarIcon,
              avatarColor: event.avatarColor,
              isStreaming: true,
            },
          ]
        })
        break

      case 'TEXT_MESSAGE_CONTENT':
        setAgentActivities((prev) =>
          prev.map((a) =>
            a.messageId === event.messageId && a.state !== 'responding'
              ? { ...a, state: 'responding', currentToolName: undefined }
              : a,
          ),
        )
        setMessages((prev) =>
          prev.map((m) =>
            m.id === event.messageId ? { ...m, content: m.content + event.delta } : m,
          ),
        )
        break

      case 'TEXT_MESSAGE_END':
        setAgentActivities((prev) =>
          prev.map((a) =>
            a.messageId === event.messageId && a.state !== 'waiting_approval'
              ? { ...a, state: 'done', currentToolName: undefined }
              : a,
          ),
        )
        setMessages((prev) =>
          // The final text is what the server saved (reasoning stripped, system notes added).
          prev.map((m) =>
            m.id === event.messageId
              ? {
                  ...m,
                  isStreaming: false,
                  content: event.content ?? m.content,
                  modelName: event.modelName,
                  tokenCount: event.tokenCount,
                }
              : m,
          ),
        )
        break

      case 'TOOL_CALL_START':
        setAgentActivities((prev) =>
          prev.map((a) =>
            a.messageId === event.parentMessageId
              ? { ...a, state: 'tool_running', currentToolName: event.toolCallName }
              : a,
          ),
        )
        setMessages((prev) =>
          prev.map((m) =>
            m.id === event.parentMessageId
              ? {
                  ...m,
                  toolCalls: [
                    ...(m.toolCalls ?? []).filter((tc) => tc.id !== event.toolCallId),
                    { id: event.toolCallId, name: event.toolCallName, status: 'running' },
                  ],
                }
              : m,
          ),
        )
        break

      case 'TOOL_CALL_END':
        setAgentActivities((prev) =>
          prev.map((a) =>
            a.messageId === event.parentMessageId
              ? { ...a, state: 'thinking', currentToolName: undefined }
              : a,
          ),
        )
        setMessages((prev) =>
          prev.map((m) =>
            m.id === event.parentMessageId
              ? {
                  ...m,
                  toolCalls: (m.toolCalls ?? []).map((tc) =>
                    tc.id === event.toolCallId
                      ? {
                          ...tc,
                          status: event.status === 'failed' ? 'failed' : event.status === 'refused' ? 'refused' : 'done',
                          error: event.error ?? undefined,
                          arguments: event.arguments ?? undefined,
                          argumentsTruncated: event.argumentsTruncated || undefined,
                          durationMs: event.durationMs ?? undefined,
                        }
                      : tc,
                  ),
                }
              : m,
          ),
        )
        break

      case 'CUSTOM':
        if (event.name === 'ORCHESTRATOR_STATUS') {
          const detail = event.value.detail
          setOrchestratorStatus(describeOrchestratorStatus(event.value.status, detail))
        } else if (event.name === 'REASONING_DELTA') {
          const val = event.value as { messageId?: string; delta?: string }
          if (val.messageId && val.delta) {
            setMessages((prev) =>
              prev.map((m) =>
                m.id === val.messageId ? { ...m, reasoning: (m.reasoning ?? '') + val.delta } : m,
              ),
            )
          }
        } else if (event.name === 'APPROVAL_REQUIRED') {
          const val = event.value
          if (val.supervisorReason) {
            setTurboEscalation({ approvalId: val.approvalId, reason: val.supervisorReason })
          }
          setAgentActivities((prev) =>
            prev.map((a) =>
              a.botId === val.botId
                ? { ...a, state: 'waiting_approval', currentToolName: undefined }
                : a,
            ),
          )
          setApprovals((prev) => {
            if (prev.some((a) => a.id === val.approvalId)) {
              return prev
            }
            return [
              ...prev,
              {
                id: val.approvalId,
                chatRoomId: val.roomId,
                botDefinitionId: val.botId,
                botName: val.botName,
                title: val.title,
                rationale: val.rationale,
                impact: val.impact,
                status: 'Pending',
                comment: null,
                createdAt: event.timestamp,
                resolvedAt: null,
              },
            ]
          })
        }
        break

      case 'RUN_FINISHED':
        setMessages((prev) => settleQueued(prev, event.unreadQueuedMessageIds))
        if (event.limitReached) {
          setRunNotice(event.reason)
        } else if (event.reason === 'Approval rejected' || event.reason === 'Approval expired') {
          // Without a notice the run just stops: tell the user why nothing else happened.
          setRunNotice(`${event.reason}. The bot did not continue.`)
        } else if (event.turnsCompleted === 0) {
          setRunNotice('No bot replied. Mention a bot with @name to choose who answers.')
        }
        setOrchestratorStatus(null)
        setAgentActivities([])
        setIsStreaming(false)
        break

      case 'RUN_ERROR':
        setMessages((prev) => settleQueued(prev, event.unreadQueuedMessageIds))
        setError(event.message)
        setOrchestratorStatus(null)
        setAgentActivities([])
        setIsStreaming(false)
        break
    }
  }, [])

  const sendMessage = useCallback(
    async (content: string, replaceActiveRun = false): Promise<boolean> => {
      const targetRoomId = roomId
      const trimmed = content.trim()
      if (!targetRoomId || !trimmed) {
        return false
      }
      // Set when the queue request turned out to have started a new run: its stream is followed below.
      let adoptedResponse: Response | undefined
      if (streamAbortRef.current !== null) {
        // A run is streaming in this tab: store the message for its next turn instead of opening a second run.
        try {
          const result = await queueRoomMessage(targetRoomId, trimmed)
          if (activeRoomIdRef.current === targetRoomId && result.queued) {
            setMessages((prev) => [
              ...prev,
              {
                id: result.messageId,
                chatRoomId: targetRoomId,
                role: 'user',
                botDefinitionId: null,
                senderName: 'User',
                content: trimmed,
                createdAt: new Date().toISOString(),
                queued: true,
              },
            ])
          }
          if (!result.response) {
            return true
          }
          // The previous run had just ended and the server started a new one for this message: follow it here.
          adoptedResponse = result.response
        } catch (err: unknown) {
          setError(err instanceof Error ? err.message : 'The message could not be queued.')
          return false
        }
      }
      let accepted = true

      setError(null)
      setRunNotice(null)
      setRoomBusy(false)
      busyContentRef.current = null
      setIsStreaming(true)
      setOrchestratorStatus('Sending...')
      setAgentActivities([])

      const optimisticId = `local-${crypto.randomUUID()}`
      const optimisticUserMessage: ChatMessageResponse = {
        id: optimisticId,
        chatRoomId: targetRoomId,
        role: 'user',
        botDefinitionId: null,
        senderName: 'User',
        content: trimmed,
        createdAt: new Date().toISOString(),
      }
      setMessages((prev) => [...prev, optimisticUserMessage])

      const controller = new AbortController()
      streamAbortRef.current = controller

      try {
        const response = adoptedResponse ?? (await openRoomChatStream(targetRoomId, trimmed, controller.signal, replaceActiveRun))
        if (!response.body) {
          throw new Error('Streaming response body is empty.')
        }
        if (adoptedResponse) {
          // Not opened with this controller's signal: let Stop end the read as well.
          controller.signal.addEventListener('abort', () => void response.body?.cancel().catch(() => {}))
        }

        if (response.status === 202) {
          // A run started elsewhere (another tab) is active: the server queued the message for it. Follow that run.
          const queued = (await response.json()) as { messageId: string }
          setMessages((prev) => prev.map((m) => (m.id === optimisticId ? { ...m, id: queued.messageId, queued: true } : m)))
          setRecovery('following')
          return true
        }

        const reader = response.body.getReader()
        const decoder = new TextDecoder()
        let buffer = ''
        let runEnded = false

        try {
          while (true) {
            const { done, value } = await reader.read()
            if (activeRoomIdRef.current !== targetRoomId) {
              break
            }

            if (done) {
              buffer += decoder.decode()
            } else {
              buffer += decoder.decode(value, { stream: true })
            }

            const frames = buffer.split(/\r?\n\r?\n/)
            buffer = done ? '' : (frames.pop() ?? '')

            for (const frame of frames) {
              if (!frame.trim()) continue
              const lines = frame
                .split(/\r?\n/)
                .filter((line) => line.startsWith('data:'))
                .map((line) => line.slice(5).trimStart())

              if (lines.length === 0) {
                continue
              }

              const rawJson = lines.join('\n')
              if (!rawJson || rawJson === '[DONE]') {
                continue
              }

              try {
                const parsed = JSON.parse(rawJson) as AguiEvent
                handleAguiEvent(parsed, targetRoomId)
                runEnded ||= parsed.type === 'RUN_FINISHED' || parsed.type === 'RUN_ERROR'
              } catch {
                // Skip malformed SSE frame without aborting the stream.
              }
            }

            if (done) {
              // The server always ends a run with RUN_FINISHED/RUN_ERROR: an earlier end means the stream was cut.
              if (!runEnded && activeRoomIdRef.current === targetRoomId) {
                setRecovery('following')
              }
              break
            }
          }
        } finally {
          await reader.cancel().catch(() => {})
          reader.releaseLock()
        }
      } catch (err: unknown) {
        if (activeRoomIdRef.current !== targetRoomId) {
          return true
        }
        if (err instanceof BackendUnreachableError || err instanceof TypeError) {
          // Network failure before or during the stream: the server may still be running the turn.
          setMessages((prev) => prev.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m)))
          setError(err instanceof BackendUnreachableError ? err.message : CONNECTION_LOST_MESSAGE)
          setRecovery('reconnecting')
        } else if (!(err instanceof DOMException && err.name === 'AbortError')) {
          setMessages((prev) => prev.filter((m) => m.id !== optimisticId))
          setError(err instanceof Error ? err.message : 'Chat stream failed.')
          if (err instanceof ApiError && err.status === 409) {
            // The busy banner keeps the text and offers to replace the run.
            busyContentRef.current = trimmed
            setRoomBusy(true)
          } else {
            accepted = false
          }
        } else {
          // Aborted by the user: drop leftover streaming placeholders ("Thinking...").
          setMessages((prev) => prev.filter((m) => !m.isStreaming))
        }
      } finally {
        if (streamAbortRef.current === controller) {
          streamAbortRef.current = null
        }
        setStreamEnds((n) => n + 1)
        if (activeRoomIdRef.current === targetRoomId) {
          setIsStreaming(false)
          setOrchestratorStatus(null)
          setAgentActivities([])
        }
      }
      return accepted
    },
    [roomId, handleAguiEvent],
  )

  const [deferredMessages, setDeferredMessages] = useState<DeferredMessage[]>([])
  const deferredRef = useRef<DeferredMessage[]>([])

  const queueForLater = useCallback(
    (content: string) => {
      const trimmed = content.trim()
      if (!roomId || !trimmed) return
      deferredRef.current = [...deferredRef.current, { id: `deferred-${crypto.randomUUID()}`, roomId, content: trimmed }]
      setDeferredMessages(deferredRef.current)
    },
    [roomId],
  )

  const cancelDeferred = useCallback((id: string) => {
    deferredRef.current = deferredRef.current.filter((m) => m.id !== id)
    setDeferredMessages(deferredRef.current)
  }, [])

  // The next deferred message of this room starts a new run once the current one is over.
  const flushDeferred = useCallback(async () => {
    const [next, ...rest] = deferredRef.current.filter((m) => m.roomId === roomId)
    if (!next) return
    deferredRef.current = rest
    setDeferredMessages(rest)
    await sendMessage(next.content)
  }, [roomId, sendMessage])
  const runIsActive = isStreaming || recovery === 'following'
  useEffect(() => {
    if (!runIsActive && streamAbortRef.current === null && deferredRef.current.length > 0) {
      void flushDeferred()
    }
  }, [runIsActive, flushDeferred, deferredMessages, streamEnds])

  const resendUndelivered = useCallback(
    async (id: string) => {
      const target = messages.find((m) => m.id === id && m.undelivered)
      if (!target) return
      setMessages((prev) => prev.map((m) => (m.id === id ? { ...m, undelivered: false } : m)))
      await sendMessage(target.content)
    },
    [messages, sendMessage],
  )

  const replaceRun = useCallback(async () => {
    const content = busyContentRef.current
    if (!content) return
    await sendMessage(content, true)
  }, [sendMessage])

  /**
   * Rewrites a message the run has not read yet (issue 553). `expectedContent` is the text the bubble shows, so a
   * second tab that changed it first wins the conflict instead of being overwritten. Resolves with null when the new
   * text is in effect, with the server's machine-readable reason when it refused, or with 'failed' for a 400/429/500
   * or unreachable backend: the bubble says nothing changed, and the transcript-wide error banner stays out of it.
   */
  const editQueuedUserMessage = useCallback(
    async (id: string, content: string, expectedContent: string): Promise<string | null> => {
      const targetRoomId = roomId
      if (!targetRoomId) return 'failed'

      try {
        await editQueuedMessageApi(targetRoomId, id, content, expectedContent)
      } catch (err) {
        if (err instanceof ApiError && err.status === 409) {
          return (err.reason as QueuedMessageConflictReason) ?? 'changed'
        }
        if (err instanceof ApiError && err.status === 404) return 'not-queued'
        return 'failed'
      }

      if (activeRoomIdRef.current === targetRoomId) {
        setMessages((prev) => prev.map((m) => (m.id === id ? { ...m, content } : m)))
      }
      return null
    },
    [roomId],
  )

  /** Drops a still-queued message so the run never reads it; same result contract as {@link editQueuedUserMessage}. */
  const removeQueuedUserMessage = useCallback(
    async (id: string): Promise<string | null> => {
      const targetRoomId = roomId
      if (!targetRoomId) return 'failed'

      try {
        await deleteQueuedMessageApi(targetRoomId, id)
      } catch (err) {
        if (err instanceof ApiError && err.status === 409) {
          return (err.reason as QueuedMessageConflictReason) ?? 'not-queued'
        }
        if (err instanceof ApiError && err.status === 404) return 'not-queued'
        return 'failed'
      }

      if (activeRoomIdRef.current === targetRoomId) {
        setMessages((prev) => prev.filter((m) => m.id !== id))
      }
      return null
    },
    [roomId],
  )

  const stopRun = useCallback(async () => {
    const targetRoomId = roomId
    if (!targetRoomId) return

    try {
      await stopRoomRun(targetRoomId)
    } catch {
      // Ignore stop errors if the run already finished.
    }

    streamAbortRef.current?.abort()
    streamAbortRef.current = null

    try {
      for (let attempt = 0; attempt < 8; attempt += 1) {
        if (activeRoomIdRef.current !== targetRoomId) return
        const status = await fetchRoomRunStatus(targetRoomId)
        if (!status.isRunning) break
        await new Promise((resolve) => setTimeout(resolve, 100))
      }
      if (activeRoomIdRef.current !== targetRoomId) return
      const updatedApprovals = await fetchRoomApprovals(targetRoomId)
      if (activeRoomIdRef.current === targetRoomId) {
        setApprovals(updatedApprovals)
      }
    } catch {
      // Ignore approval refresh errors.
    }

    if (activeRoomIdRef.current === targetRoomId) {
      setMessages((prev) => prev.filter((m) => !m.isStreaming))
      setIsStreaming(false)
      setOrchestratorStatus(null)
      setAgentActivities([])
    }
  }, [roomId])

  const resolveApprovalItem = useCallback(
    async (approvalId: string, approved: boolean, comment: string | null) => {
      const targetRoomId = roomId
      await resolveApproval(approvalId, { approved, comment })
      if (targetRoomId && activeRoomIdRef.current !== targetRoomId) {
        return
      }

      setTurboEscalation((current) => current?.approvalId === approvalId ? null : current)
      setApprovals((prev) =>
        prev.map((a) =>
          a.id === approvalId
            ? {
                ...a,
                status: approved ? 'Approved' : 'Rejected',
                comment,
                resolvedAt: new Date().toISOString(),
              }
            : a,
        ),
      )

      // If no active SSE stream is connected (e.g. after browser refresh),
      // re-fetch room messages/approvals and poll briefly if the run is still finishing.
      if (!targetRoomId || streamAbortRef.current !== null) {
        return
      }

      try {
        const [refreshedMessages, refreshedApprovals] = await Promise.all([
          fetchRoomMessages(targetRoomId, undefined, { limit: MESSAGE_PAGE_SIZE }),
          fetchRoomApprovals(targetRoomId),
        ])
        if (activeRoomIdRef.current !== targetRoomId) {
          return
        }
        setMessages((prev) => mergeLatestPage(prev, toViewMessages(refreshedMessages)))
        setHasOlder((prev) => prev && refreshedMessages.length >= MESSAGE_PAGE_SIZE)
        setApprovals(refreshedApprovals)

        let running = (await fetchRoomRunStatus(targetRoomId)).isRunning
        for (let attempt = 0; running && attempt < 15; attempt++) {
          await new Promise((resolve) => setTimeout(resolve, 250))
          if (activeRoomIdRef.current !== targetRoomId) {
            return
          }
          running = (await fetchRoomRunStatus(targetRoomId)).isRunning
        }

        const [finalMessages, finalApprovals] = await Promise.all([
          fetchRoomMessages(targetRoomId, undefined, { limit: MESSAGE_PAGE_SIZE }),
          fetchRoomApprovals(targetRoomId),
        ])
        if (activeRoomIdRef.current !== targetRoomId) {
          return
        }
        setMessages((prev) => mergeLatestPage(prev, toViewMessages(finalMessages)))
        setHasOlder((prev) => prev && finalMessages.length >= MESSAGE_PAGE_SIZE)
        setApprovals(finalApprovals)
      } catch {
        // Ignore refresh/status errors after approval resolution succeeded.
      }
    },
    [roomId],
  )

  const clearMessages = useCallback(async (backupCopyNames?: string[]) => {
    const targetRoomId = roomId
    if (!targetRoomId) return
    await clearRoomMessages(targetRoomId, backupCopyNames)
    if (activeRoomIdRef.current === targetRoomId) {
      setMessages([])
      setHasOlder(false)
      setApprovals([])
    }
  }, [roomId])

  const loadOlder = useCallback(async () => {
    const targetRoomId = roomId
    const oldest = messages[0]
    if (!targetRoomId || !oldest || isLoadingOlder) return false
    setIsLoadingOlder(true)
    try {
      const older = await fetchRoomMessages(targetRoomId, undefined, { limit: MESSAGE_PAGE_SIZE, before: oldest.createdAt })
      // The reader moved on to another room, so nothing was added to what they are looking at.
      if (activeRoomIdRef.current !== targetRoomId) return false
      const loadedIds = new Set(messages.map((m) => m.id))
      const added = older.filter((m) => !loadedIds.has(m.id)).length
      setMessages((prev) => {
        const known = new Set(prev.map((m) => m.id))
        return [...toViewMessages(older).filter((m) => !known.has(m.id)), ...prev]
      })
      setHasOlder(older.length >= MESSAGE_PAGE_SIZE)
      return added > 0
    } catch (err: unknown) {
      if (activeRoomIdRef.current === targetRoomId) {
        setError(err instanceof Error ? err.message : 'Failed to load older messages.')
      }
      return false
    } finally {
      setIsLoadingOlder(false)
    }
  }, [roomId, messages, isLoadingOlder])

  return {
    messages,
    hasOlder,
    isLoadingOlder,
    loadOlder,
    approvals,
    isLoading,
    isStreaming: isStreaming || recovery === 'following',
    orchestratorStatus,
    agentActivities,
    error,
    runNotice,
    turboEscalation,
    roomBusy,
    connectionLost: recovery === 'reconnecting',
    sendMessage,
    deferredMessages: deferredMessages.filter((m) => m.roomId === roomId),
    queueForLater,
    cancelDeferred,
    editQueuedUserMessage,
    removeQueuedUserMessage,
    resendUndelivered,
    replaceRun,
    stopRun,
    resolveApprovalItem,
    clearMessages,
  }
}
