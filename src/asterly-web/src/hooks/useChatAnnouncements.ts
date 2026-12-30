import { useEffect, useRef, useState } from 'react'
import type { useRoomChat } from './useRoomChat'

type RoomChat = ReturnType<typeof useRoomChat>

interface ChatAnnouncement {
  roomId: string | null
  text: string
}

/**
 * Screen readers: announce a finished bot reply (never every streamed token) and each new pending approval once.
 * History that was already on screen when the room opened is not announced.
 *
 * Each announcement carries the room it was made in: the caller shows it only while that room is on screen.
 */
export function useChatAnnouncements({
  activeRoomId,
  messages,
  approvals,
  isLoading,
  isStreaming,
  connectionLost,
}: Pick<RoomChat, 'messages' | 'approvals' | 'isLoading' | 'isStreaming' | 'connectionLost'> & {
  activeRoomId: string | null
}) {
  const [replyAnnouncement, setReplyAnnouncement] = useState<ChatAnnouncement>({ roomId: null, text: '' })
  const [approvalAnnouncement, setApprovalAnnouncement] = useState<ChatAnnouncement>({ roomId: null, text: '' })
  const wasStreaming = useRef(false)
  // Ids already on screen when the current run started; the end of a run may only announce a message it wrote.
  const runBaselineIds = useRef<Set<string> | null>(null)
  // Ids on screen when a reconnect gap starts, with the room they belong to: the run may have ended inside the gap,
  // so its reply has to stay findable, and a baseline left by another room must never make history announceable.
  const reconnectBaseline = useRef<{ roomId: string | null; ids: Set<string> } | null>(null)
  const wasConnectionLost = useRef(false)
  const announcedApprovalIds = useRef<Set<string> | null>(null)
  const announcedRoomId = useRef<string | null>(null)

  useEffect(() => {
    const runStarted = !wasStreaming.current && isStreaming
    // A reply is announced when a run ends (streaming goes from true to false), so loaded history never is.
    const runEnded = wasStreaming.current && !isStreaming
    // A reconnect gap can hide the end of a run: while it is open the client never streams, so isStreaming stays
    // false even while the bot works; the edge that announces is the gap closing, not the streaming flag.
    const reconnectStarted = !wasConnectionLost.current && connectionLost
    const reconnectEnded = wasConnectionLost.current && !connectionLost
    wasStreaming.current = isStreaming
    wasConnectionLost.current = connectionLost
    if (runStarted) {
      // A partial turn loaded from a room whose run this client did not start stays announceable, so the
      // baseline holds only the finished history.
      runBaselineIds.current = new Set(messages.filter((m) => !m.isStreaming).map((m) => m.id))
      // The strip used to say what each bot was doing; now that it is silent, a run that starts and stalls would
      // announce nothing at all. Constant text only - a tool name is model-controlled and must not reach a live region.
      setReplyAnnouncement({ roomId: activeRoomId, text: 'Run started' })
      return
    }
    if (reconnectStarted) {
      // Nothing is announced here: the gap itself is reported by the visible banner, and claiming 'Run started'
      // would assert a run the client has no evidence of. Snapshot only, so the reply stays findable when it closes.
      reconnectBaseline.current = { roomId: activeRoomId, ids: new Set(messages.filter((m) => !m.isStreaming).map((m) => m.id)) }
      return
    }
    if (!runEnded && !reconnectEnded) return
    // The reconnect baseline belongs to the room it was taken in: after a room switch during the gap it must not
    // make the new room's loaded history announceable, so a mismatch is treated as no baseline at all, which is the
    // same fail-closed rule the streaming path uses.
    const baseline = runEnded ? runBaselineIds.current : reconnectBaseline.current?.roomId === activeRoomId ? reconnectBaseline.current.ids : null
    runBaselineIds.current = null
    reconnectBaseline.current = null
    // Fail closed: without a baseline from this run's start we cannot tell a fresh reply from loaded history,
    // and announcing stale text is exactly the bug this guard fixes - so announce nothing and clear instead.
    // A room switch ends the run before the new room's messages arrive, so the list can still hold the room
    // that was left: only a message belonging to the room on screen may be announced into its live region.
    const finished = [...messages]
      .reverse()
      .find(
        (m) =>
          baseline !== null &&
          !baseline.has(m.id) &&
          m.chatRoomId === activeRoomId &&
          m.role !== 'user' &&
          !m.isStreaming &&
          m.content.trim().length > 0,
      )
    if (!finished) {
      // A run that wrote nothing still ends: clearing keeps the visible "Run stopped"/alert banner the only
      // announcement, and makes the next run's start a real DOM change instead of the same string twice.
      setReplyAnnouncement({ roomId: activeRoomId, text: '' })
      return
    }
    const text = finished.content.trim()
    setReplyAnnouncement({ roomId: activeRoomId, text: `${finished.senderName} replied: ${text.length > 300 ? `${text.slice(0, 300)}...` : text}` })
  }, [messages, isStreaming, connectionLost, activeRoomId])

  useEffect(() => {
    if (announcedRoomId.current !== activeRoomId) {
      announcedRoomId.current = activeRoomId
      announcedApprovalIds.current = null
    }
    const pending = approvals.filter((a) => a.status === 'Pending')
    if (announcedApprovalIds.current === null) {
      if (!isLoading) announcedApprovalIds.current = new Set(pending.map((a) => a.id))
      return
    }
    const fresh = pending.filter((a) => !announcedApprovalIds.current!.has(a.id))
    if (fresh.length === 0) return
    fresh.forEach((a) => announcedApprovalIds.current!.add(a.id))
    setApprovalAnnouncement({ roomId: activeRoomId, text: fresh.map((a) => `${a.botName} requests approval: ${a.title}`).join('. ') })
  }, [approvals, isLoading, activeRoomId])

  return { replyAnnouncement, approvalAnnouncement }
}
