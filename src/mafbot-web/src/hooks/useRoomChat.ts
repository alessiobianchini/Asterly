import { useCallback, useEffect, useRef, useState } from 'react'
import {
  clearRoomMessages,
  fetchRoomApprovals,
  fetchRoomMessages,
  fetchRoomRunStatus,
  openRoomChatStream,
  resolveApproval,
  stopRoomRun,
} from '../api/client'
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
  approvals: PendingApprovalResponse[]
  isLoading: boolean
  isStreaming: boolean
  orchestratorStatus: string | null
  agentActivities: AgentActivity[]
  error: string | null
  sendMessage: (content: string) => Promise<void>
  stopRun: () => Promise<void>
  resolveApprovalItem: (
    approvalId: string,
    approved: boolean,
    comment: string | null,
  ) => Promise<void>
  clearMessages: () => Promise<void>
}

export function useRoomChat(roomId: string | null): UseRoomChatResult {
  const [messages, setMessages] = useState<ChatMessageResponse[]>([])
  const [approvals, setApprovals] = useState<PendingApprovalResponse[]>([])
  const [isLoading, setIsLoading] = useState(false)
  const [isStreaming, setIsStreaming] = useState(false)
  const [orchestratorStatus, setOrchestratorStatus] = useState<string | null>(null)
  const [agentActivities, setAgentActivities] = useState<AgentActivity[]>([])
  const [error, setError] = useState<string | null>(null)
  const activeRoomIdRef = useRef<string | null>(roomId)
  const historyAbortRef = useRef<AbortController | null>(null)
  const streamAbortRef = useRef<AbortController | null>(null)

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
        setApprovals([])
        setIsLoading(false)
        setIsStreaming(false)
        setOrchestratorStatus(null)
        setAgentActivities([])
        setError(null)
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
        return Promise.all([
          fetchRoomMessages(targetRoomId, controller.signal),
          fetchRoomApprovals(targetRoomId, undefined, controller.signal),
        ])
      })
      .then((result) => {
        if (cancelled || activeRoomIdRef.current !== targetRoomId || !result) return
        const [loadedMessages, loadedApprovals] = result
        setMessages(
          loadedMessages.map((m) => ({
            ...m,
            toolCalls: m.toolCalls ?? parseToolCallsJson(m.toolCallsJson),
          })),
        )
        setApprovals(loadedApprovals)
      })
      .catch((err: unknown) => {
        if (cancelled || activeRoomIdRef.current !== targetRoomId) return
        setError(err instanceof Error ? err.message : 'Failed to load room history.')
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
  }, [roomId])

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
          prev.map((m) => (m.id === event.messageId ? { ...m, isStreaming: false } : m)),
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
                    tc.id === event.toolCallId ? { ...tc, status: 'done' } : tc,
                  ),
                }
              : m,
          ),
        )
        break

      case 'CUSTOM':
        if (event.name === 'ORCHESTRATOR_STATUS') {
          const detail = event.value.detail
          setOrchestratorStatus(detail ? `${event.value.status}: ${detail}` : event.value.status)
        } else if (event.name === 'APPROVAL_REQUIRED') {
          const val = event.value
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
        setOrchestratorStatus(null)
        setAgentActivities([])
        setIsStreaming(false)
        break

      case 'RUN_ERROR':
        setError(event.message)
        setOrchestratorStatus(null)
        setAgentActivities([])
        setIsStreaming(false)
        break
    }
  }, [])

  const sendMessage = useCallback(
    async (content: string) => {
      const targetRoomId = roomId
      const trimmed = content.trim()
      if (!targetRoomId || !trimmed || streamAbortRef.current !== null) {
        return
      }

      setError(null)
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
        const response = await openRoomChatStream(targetRoomId, trimmed, controller.signal)
        if (!response.body) {
          throw new Error('Streaming response body is empty.')
        }

        const reader = response.body.getReader()
        const decoder = new TextDecoder()
        let buffer = ''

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
              } catch {
                // Skip malformed SSE frame without aborting the stream.
              }
            }

            if (done) {
              break
            }
          }
        } finally {
          await reader.cancel().catch(() => {})
          reader.releaseLock()
        }
      } catch (err: unknown) {
        if (activeRoomIdRef.current !== targetRoomId) {
          return
        }
        if (!(err instanceof DOMException && err.name === 'AbortError')) {
          setMessages((prev) => prev.filter((m) => m.id !== optimisticId))
          setError(err instanceof Error ? err.message : 'Chat stream failed.')
        }
      } finally {
        if (streamAbortRef.current === controller) {
          streamAbortRef.current = null
        }
        if (activeRoomIdRef.current === targetRoomId) {
          setIsStreaming(false)
          setOrchestratorStatus(null)
          setAgentActivities([])
        }
      }
    },
    [roomId, handleAguiEvent],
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
          fetchRoomMessages(targetRoomId),
          fetchRoomApprovals(targetRoomId),
        ])
        if (activeRoomIdRef.current !== targetRoomId) {
          return
        }
        setMessages(
          refreshedMessages.map((m) => ({
            ...m,
            toolCalls: m.toolCalls ?? parseToolCallsJson(m.toolCallsJson),
          })),
        )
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
          fetchRoomMessages(targetRoomId),
          fetchRoomApprovals(targetRoomId),
        ])
        if (activeRoomIdRef.current !== targetRoomId) {
          return
        }
        setMessages(
          finalMessages.map((m) => ({
            ...m,
            toolCalls: m.toolCalls ?? parseToolCallsJson(m.toolCallsJson),
          })),
        )
        setApprovals(finalApprovals)
      } catch {
        // Ignore refresh/status errors after approval resolution succeeded.
      }
    },
    [roomId],
  )

  const clearMessages = useCallback(async () => {
    const targetRoomId = roomId
    if (!targetRoomId) return
    await clearRoomMessages(targetRoomId)
    if (activeRoomIdRef.current === targetRoomId) {
      setMessages([])
      setApprovals([])
    }
  }, [roomId])

  return {
    messages,
    approvals,
    isLoading,
    isStreaming,
    orchestratorStatus,
    agentActivities,
    error,
    sendMessage,
    stopRun,
    resolveApprovalItem,
    clearMessages,
  }
}
