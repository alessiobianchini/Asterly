import { useCallback, useEffect, useRef, useState } from 'react'
import {
  fetchRoomApprovals,
  fetchRoomMessages,
  openRoomChatStream,
  resolveApproval,
  stopRoomRun,
} from '../api/client'
import type {
  AguiEvent,
  ChatMessageResponse,
  PendingApprovalResponse,
} from '../types/api'

export interface UseRoomChatResult {
  messages: ChatMessageResponse[]
  approvals: PendingApprovalResponse[]
  isLoading: boolean
  isStreaming: boolean
  orchestratorStatus: string | null
  error: string | null
  sendMessage: (content: string) => Promise<void>
  stopRun: () => Promise<void>
  resolveApprovalItem: (
    approvalId: string,
    approved: boolean,
    comment: string | null,
  ) => Promise<void>
}

export function useRoomChat(roomId: string | null): UseRoomChatResult {
  const [messages, setMessages] = useState<ChatMessageResponse[]>([])
  const [approvals, setApprovals] = useState<PendingApprovalResponse[]>([])
  const [isLoading, setIsLoading] = useState(false)
  const [isStreaming, setIsStreaming] = useState(false)
  const [orchestratorStatus, setOrchestratorStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const abortControllerRef = useRef<AbortController | null>(null)

  useEffect(() => {
    if (!roomId) {
      return
    }

    let cancelled = false
    const controller = new AbortController()
    abortControllerRef.current = controller

    Promise.resolve()
      .then(() => {
        if (cancelled) return
        setIsLoading(true)
        setIsStreaming(false)
        setOrchestratorStatus(null)
        setError(null)
        return Promise.all([fetchRoomMessages(roomId), fetchRoomApprovals(roomId)])
      })
      .then((result) => {
        if (cancelled || !result) return
        const [loadedMessages, loadedApprovals] = result
        setMessages(loadedMessages)
        setApprovals(loadedApprovals)
      })
      .catch((err: unknown) => {
        if (cancelled) return
        setError(err instanceof Error ? err.message : 'Failed to load room history.')
      })
      .finally(() => {
        if (!cancelled) {
          setIsLoading(false)
        }
      })

    return () => {
      cancelled = true
      controller.abort()
      if (abortControllerRef.current === controller) {
        abortControllerRef.current = null
      }
    }
  }, [roomId])

  const handleAguiEvent = useCallback((event: AguiEvent) => {
    switch (event.type) {
      case 'RUN_STARTED':
        setOrchestratorStatus('Starting turn...')
        break

      case 'TEXT_MESSAGE_START':
        setOrchestratorStatus(`${event.botName} is responding...`)
        setMessages((prev) => {
          if (prev.some((m) => m.id === event.messageId)) {
            return prev
          }
          return [
            ...prev,
            {
              id: event.messageId,
              chatRoomId: roomId ?? '',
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
        setMessages((prev) =>
          prev.map((m) =>
            m.id === event.messageId ? { ...m, content: m.content + event.delta } : m,
          ),
        )
        break

      case 'TEXT_MESSAGE_END':
        setMessages((prev) =>
          prev.map((m) => (m.id === event.messageId ? { ...m, isStreaming: false } : m)),
        )
        break

      case 'CUSTOM':
        if (event.name === 'ORCHESTRATOR_STATUS') {
          const detail = event.value.detail
          setOrchestratorStatus(detail ? `${event.value.status}: ${detail}` : event.value.status)
        } else if (event.name === 'APPROVAL_REQUIRED') {
          const val = event.value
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
        setIsStreaming(false)
        break

      case 'RUN_ERROR':
        setError(event.message)
        setOrchestratorStatus(null)
        setIsStreaming(false)
        break
    }
  }, [roomId])

  const sendMessage = useCallback(
    async (content: string) => {
      const trimmed = content.trim()
      if (!roomId || !trimmed || isStreaming) {
        return
      }

      setError(null)
      setIsStreaming(true)
      setOrchestratorStatus('Sending...')

      const optimisticUserMessage: ChatMessageResponse = {
        id: `local-${crypto.randomUUID()}`,
        chatRoomId: roomId,
        role: 'user',
        botDefinitionId: null,
        senderName: 'User',
        content: trimmed,
        createdAt: new Date().toISOString(),
      }
      setMessages((prev) => [...prev, optimisticUserMessage])

      const controller = new AbortController()
      abortControllerRef.current = controller

      try {
        const response = await openRoomChatStream(roomId, trimmed, controller.signal)
        if (!response.body) {
          throw new Error('Streaming response body is empty.')
        }

        const reader = response.body.getReader()
        const decoder = new TextDecoder()
        let buffer = ''

        while (true) {
          const { done, value } = await reader.read()
          if (done) {
            break
          }

          buffer += decoder.decode(value, { stream: true })
          const frames = buffer.split(/\r?\n\r?\n/)
          buffer = frames.pop() ?? ''

          for (const frame of frames) {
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

            const parsed = JSON.parse(rawJson) as AguiEvent
            handleAguiEvent(parsed)
          }
        }
      } catch (err: unknown) {
        if (err instanceof DOMException && err.name === 'AbortError') {
          setOrchestratorStatus('Stopped')
        } else {
          setError(err instanceof Error ? err.message : 'Chat stream failed.')
        }
      } finally {
        abortControllerRef.current = null
        setIsStreaming(false)
        setOrchestratorStatus(null)
      }
    },
    [roomId, isStreaming, handleAguiEvent],
  )

  const stopRun = useCallback(async () => {
    if (!roomId) return
    abortControllerRef.current?.abort()
    try {
      await stopRoomRun(roomId)
    } catch {
      // Ignore stop errors if the run already finished.
    } finally {
      setIsStreaming(false)
      setOrchestratorStatus(null)
    }
  }, [roomId])

  const resolveApprovalItem = useCallback(
    async (approvalId: string, approved: boolean, comment: string | null) => {
      await resolveApproval(approvalId, { approved, comment })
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
    },
    [],
  )

  return {
    messages,
    approvals,
    isLoading,
    isStreaming,
    orchestratorStatus,
    error,
    sendMessage,
    stopRun,
    resolveApprovalItem,
  }
}
