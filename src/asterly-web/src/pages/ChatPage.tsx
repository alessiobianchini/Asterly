import { FirstRunGuide } from '../components/FirstRunGuide'
import { KeyboardShortcutsDialog } from '../components/KeyboardShortcutsDialog'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { Activity, ArrowDown, BookOpen, Download, Eraser, Paperclip, Pencil, Search, Send, Settings, ShieldAlert, Square, X } from 'lucide-react'
import {
  fetchBots,
  fetchRooms,
  archiveRoom,
  deleteRoom,
  openDirectRoom,
  type RoomErasureResult,
} from '../api/client'
import { ApprovalCard } from '../components/ApprovalCard'
import { AgentActivityBar } from '../components/AgentActivityBar'
import { AutomationStatusPill } from '../components/AutomationStatusPill'
import { ChatMessage } from '../components/ChatMessage'
import { MentionList } from '../components/MentionList'
import { RoomBotStack } from '../components/RoomBotStack'
import { TurboBanner } from '../components/TurboBanner'
import { TurboLogPanel } from '../components/TurboLogPanel'
import { TurboModeControl } from '../components/TurboModeControl'
import { useTurboMode } from '../hooks/useTurboMode'
import { MAX_MESSAGE_LENGTH, MESSAGE_COUNTER_THRESHOLD } from '../chatLimits'
import { transcriptWindow } from '../transcriptWindow'
import { RoomSidebar } from '../components/RoomSidebar'
import { useConfirm } from '../components/ui/ConfirmDialog/useConfirm'
import { usePendingApprovals } from '../hooks/usePendingApprovals'
import { useRoomChat } from '../hooks/useRoomChat'
import { useBackupErasureOption } from '../hooks/useBackupErasureOption'
import { useChatAnnouncements } from '../hooks/useChatAnnouncements'
import { useChatAutoScroll } from '../hooks/useChatAutoScroll'
import { useDocumentTitle } from '../hooks/useDocumentTitle'
import { useTurboAuditLog } from '../hooks/useTurboAuditLog'
import { backupCopiesKeptNotice } from '../backupErasureNotice'
import type { BotResponse, RoomResponse } from '../types/api'

/** Same rule as the server (SpeakerSelector.ExtractMentionedBots): "@Name", case-insensitive, not inside a word. */
function mentionsAnyBot(text: string, botNames: string[]): boolean {
  const lower = text.toLowerCase()
  const isWordChar = (ch: string | undefined) => ch !== undefined && /[\p{L}\p{N}]/u.test(ch)
  return botNames.some((name) => {
    const token = `@${name.toLowerCase()}`
    for (let i = lower.indexOf(token); i >= 0; i = lower.indexOf(token, i + token.length)) {
      if (!isWordChar(lower[i - 1]) && !isWordChar(lower[i + token.length])) return true
    }
    return false
  })
}

export function ChatPage() {
  const navigate = useNavigate()
  const confirm = useConfirm()
  const [searchParams] = useSearchParams()
  // Read once on mount: ?room= comes from links opened by the desktop tray notifications.
  const requestedRoomId = useRef(searchParams.get('room'))
  const [rooms, setRooms] = useState<RoomResponse[]>([])
  const [allBots, setAllBots] = useState<BotResponse[]>([])
  const [activeRoomId, setActiveRoomId] = useState<string | null>(null)
  const pendingApprovals = usePendingApprovals()
  const [inputValue, setInputValue] = useState('')
  const [isShortcutsOpen, setIsShortcutsOpen] = useState(false)
  const [isMoreOpen, setIsMoreOpen] = useState(false)
  const [searchQuery, setSearchQuery] = useState('')
  const [mentionQuery, setMentionQuery] = useState<string | null>(null)
  const [highlightedMentionIndex, setHighlightedMentionIndex] = useState(0)
  const [mentionHint, setMentionHint] = useState<string | null>(null)
  const [pageError, setPageError] = useState<string | null>(null)
  // The one place a room action answers with text: 'success' is the emerald line, 'warning' the
  // amber one used when a delete succeeded but a backup copy still holds what was erased (#1071).
  const [roomActionNotice, setRoomActionNotice] = useState<{ text: string; tone: 'success' | 'warning' } | null>(null)
  const {
    turboAuditEntries,
    turboAuditError,
    turboAuditRoomId,
    isTurboAuditOpen,
    setIsTurboAuditOpen,
    loadTurboAudit,
    handleToggleTurboAudit,
  } = useTurboAuditLog()
  const inputRef = useRef<HTMLTextAreaElement | null>(null)
  const { viewportRef, contentRef, handleScroll, scrollToBottom, isFollowing } = useChatAutoScroll(activeRoomId)

  const [workspaceStatus, setWorkspaceStatus] = useState<'loading' | 'ready' | 'error'>('loading')
  const [workspaceReload, setWorkspaceReload] = useState(0)
  const [copiedMessageId, setCopiedMessageId] = useState<string | null>(null)
  const [copyError, setCopyError] = useState<string | null>(null)

  async function copyMessage(id: string, content: string) {
    try {
      await navigator.clipboard.writeText(content)
      setCopyError(null)
      setCopiedMessageId(id)
      window.setTimeout(() => setCopiedMessageId((current) => (current === id ? null : current)), 2000)
    } catch {
      setCopiedMessageId(null)
      setCopyError('Could not copy the message. Allow clipboard access and try again.')
    }
  }

  useEffect(() => {
    let cancelled = false
    Promise.all([fetchRooms(), fetchBots()])
      .then(([loadedRooms, loadedBots]) => {
        if (cancelled) return
        setWorkspaceStatus('ready')
        setPageError(null)
        setRooms(loadedRooms)
        setAllBots(loadedBots)
        if (loadedRooms.length > 0) {
          const defaultRoom = loadedRooms.find((r) => !r.isDirect) ?? loadedRooms[0]
          const requestedRoom = loadedRooms.find((r) => r.id === requestedRoomId.current)
          setActiveRoomId((prev) => prev ?? requestedRoom?.id ?? defaultRoom.id)
        }
      })
      .catch((err: unknown) => {
        if (cancelled) return
        setWorkspaceStatus('error')
        setPageError(err instanceof Error ? err.message : 'Failed to load workspace.')
      })

    return () => {
      cancelled = true
    }
  }, [workspaceReload])

  const activeRoom = useMemo(
    () => rooms.find((r) => r.id === activeRoomId) ?? null,
    [rooms, activeRoomId],
  )

  useDocumentTitle(activeRoom?.name)

  const botLookup = useMemo(() => {
    const map = new Map<string, { avatarIcon: string; avatarColor: string }>()
    for (const bot of allBots) {
      map.set(bot.id, { avatarIcon: bot.avatarIcon, avatarColor: bot.avatarColor })
    }
    if (activeRoom) {
      for (const bot of activeRoom.bots) {
        map.set(bot.id, { avatarIcon: bot.avatarIcon, avatarColor: bot.avatarColor })
      }
    }
    return map
  }, [allBots, activeRoom])

  const {
    messages,
    hasOlder,
    isLoadingOlder,
    loadOlder,
    approvals,
    isLoading,
    isStreaming,
    orchestratorStatus,
    agentActivities,
    error: chatError,
    runNotice,
    turboEscalation,
    roomBusy,
    connectionLost,
    replaceRun,
    sendMessage,
    deferredMessages,
    queueForLater,
    cancelDeferred,
    editQueuedUserMessage,
    removeQueuedUserMessage,
    resendUndelivered,
    stopRun,
    resolveApprovalItem,
    clearMessages,
  } = useRoomChat(activeRoomId)

  const mentionCandidates = useMemo(() => {
    if (mentionQuery === null || !activeRoom) return []
    const q = mentionQuery.toLowerCase()
    return activeRoom.bots.filter(
      (b) => b.isEnabled && b.name.toLowerCase().includes(q),
    )
  }, [mentionQuery, activeRoom])

  function updateMentionState(value: string) {
    if (activeRoom?.isDirect) {
      setMentionQuery(null)
      return
    }
    const match = value.match(/(?:^|\s)@([a-zA-Z0-9_-]*)$/)
    if (match) {
      setMentionQuery(match[1])
      setHighlightedMentionIndex(0)
    } else {
      setMentionQuery(null)
    }
  }

  function handleInputChange(value: string) {
    setInputValue(value)
    setMentionHint(null)
    updateMentionState(value)
  }

  useEffect(() => {
    if (!isStreaming && activeRoomId) {
      inputRef.current?.focus({ preventScroll: true })
    }
  }, [isStreaming, activeRoomId])

  function insertMention(botName: string) {
    const replaced = inputValue.replace(/(?:^|\s)@([a-zA-Z0-9_-]*)$/, (full) => {
      const leadingSpace = full.startsWith(' ') ? ' ' : ''
      return `${leadingSpace}@${botName} `
    })
    setInputValue(replaced)
    setMentionQuery(null)
    inputRef.current?.focus()
  }

  async function handleSubmit(e?: FormEvent, later = false) {
    e?.preventDefault()
    if (!inputValue.trim() || !activeRoomId || inputValue.length > MAX_MESSAGE_LENGTH) return
    if (activeRoom?.mentionOnly && !activeRoom.isDirect && !mentionsAnyBot(inputValue, activeRoom.bots.map((b) => b.name))) {
      setMentionHint('This room only replies to @mentions. Start your message with @botName, for example @Researcher.')
      return
    }
    setMentionHint(null)
    const text = inputValue
    setInputValue('')
    setMentionQuery(null)
    if (later && isStreaming) {
      queueForLater(text)
      return
    }
    // A refused send (429, 400, 500) must not lose the prompt: put the text back unless the user typed something new.
    const accepted = await sendMessage(text)
    if (!accepted) {
      setInputValue((current) => (current.trim() === '' ? text : current))
    }
  }

  function handleKeyDown(e: KeyboardEvent<HTMLTextAreaElement>) {
    if (mentionQuery !== null && mentionCandidates.length > 0) {
      if (e.key === 'ArrowDown') {
        e.preventDefault()
        setHighlightedMentionIndex((i) => (i + 1) % mentionCandidates.length)
        return
      }
      if (e.key === 'ArrowUp') {
        e.preventDefault()
        setHighlightedMentionIndex((i) =>
          (i - 1 + mentionCandidates.length) % mentionCandidates.length,
        )
        return
      }
      if (e.key === 'Enter' || e.key === 'Tab') {
        e.preventDefault()
        const selected = mentionCandidates[highlightedMentionIndex] ?? mentionCandidates[0]
        if (selected) {
          insertMention(selected.name)
        }
        return
      }
      if (e.key === 'Escape') {
        e.preventDefault()
        setMentionQuery(null)
        return
      }
    }

    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault()
      // Ctrl/Cmd+Enter while a run is active holds the message until the run ends.
      void handleSubmit(undefined, e.ctrlKey || e.metaKey)
    }
  }

  /**
   * Runs a room action and hands back the line it answers with: the warning when a backup copy survived
   * (#1071), or null. The caller decides *when* to show it, because a write made while the confirm dialog
   * is still open is not reliably announced (issue 1076).
   */
  async function runRoomAction(action: () => Promise<RoomErasureResult | undefined>, fallbackMessage: string) {
    setPageError(null)
    // Cleared before the request, so an action that erased everything takes the previous warning back
    // down instead of leaving it standing as if a copy had survived (issue 1076 AC1).
    setRoomActionNotice(null)
    try {
      return erasureNotice(await action())
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : fallbackMessage)
      return null
    }
  }

  /** The warning a delete that could not erase every backup copy has to show, or null for the normal answer. */
  function erasureNotice(erasure: RoomErasureResult | undefined) {
    const keptNotice = backupCopiesKeptNotice(erasure?.backupCopiesKept ?? 0)
    return keptNotice ? { text: keptNotice, tone: 'warning' as const } : null
  }

  const turbo = useTurboMode({ activeRoom, setRooms, setPageError })
  const { toggle: handleToggleTurboMode } = turbo

  useEffect(() => {
    function handleHelpShortcut(event: globalThis.KeyboardEvent) {
      if (event.key !== '?' || event.ctrlKey || event.metaKey || event.altKey) return
      const target = event.target
      if (target instanceof HTMLElement && (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName))) return
      event.preventDefault()
      setIsShortcutsOpen(true)
    }
    window.addEventListener('keydown', handleHelpShortcut)
    return () => window.removeEventListener('keydown', handleHelpShortcut)
  }, [])

  // Layout effect: the listener must track the active room in the same commit that renders the toggle,
  // otherwise a shortcut pressed right after the room loads is handled by the stale (no-room) listener.
  useLayoutEffect(() => {
    function handleTurboShortcut(event: globalThis.KeyboardEvent) {
      if (event.ctrlKey && event.shiftKey && event.key.toLowerCase() === 't' && activeRoom) {
        // Never flip a permission switch from a keystroke meant for a text field.
        const target = event.target
        if (
          target instanceof HTMLElement &&
          (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName))
        ) {
          return
        }
        event.preventDefault()
        void handleToggleTurboMode()
      }
    }

    window.addEventListener('keydown', handleTurboShortcut)
    return () => window.removeEventListener('keydown', handleTurboShortcut)
  }, [activeRoom, handleToggleTurboMode])

  // Opening another room is a context change: the line about what a delete left in a backup belongs to
  // the room it was said in, so it must not be readable here (issue 1076 AC2).
  function handleSelectRoom(roomId: string) {
    setRoomActionNotice(null)
    setActiveRoomId(roomId)
  }

  async function handleSelectBot(botId: string) {
    setPageError(null)
    setRoomActionNotice(null)
    try {
      const directRoom = await openDirectRoom(botId)
      setRooms((prev) => {
        const exists = prev.some((r) => r.id === directRoom.id)
        return exists
          ? prev.map((r) => (r.id === directRoom.id ? directRoom : r))
          : [...prev, directRoom]
      })
      setActiveRoomId(directRoom.id)
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : 'Failed to open direct chat.')
    }
  }

  async function handleArchiveRoom(roomId: string, isArchived: boolean) {
    setPageError(null)
    setRoomActionNotice(null)
    try {
      const updated = await archiveRoom(roomId, isArchived)
      setRooms((previous) => previous.map((room) => room.id === updated.id ? updated : room))
      setRoomActionNotice({ text: `Room "${updated.name}" ${isArchived ? 'archived' : 'unarchived'}.`, tone: 'success' })
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : 'Failed to update room archive status.')
    }
  }

  const askAboutBackupCopies = useBackupErasureOption()

  async function handleDeleteRoom(roomId: string) {
    setPageError(null)
    setRoomActionNotice(null)
    try {
      // Asked before the request: the names are the snapshot the server is allowed to remove,
      // and a delete that never happens must not have cost the user a restore point (#598).
      const backupCopyNames = await askAboutBackupCopies()
      const erasure = await deleteRoom(roomId, backupCopyNames)
      const remainingRooms = rooms.filter((room) => room.id !== roomId)
      const fallbackRoom =
        remainingRooms.find((room) => !room.isDirect && !room.isArchived) ??
        remainingRooms.find((room) => !room.isArchived) ??
        remainingRooms[0]
      setRooms(remainingRooms)
      setActiveRoomId((current) => current === roomId ? fallbackRoom?.id ?? null : current)
      // The room is gone, so the list is refreshed either way; a surviving backup only adds the
      // warning the user has to see (#1071).
      setRoomActionNotice(erasureNotice(erasure) ?? { text: 'Room deleted.', tone: 'success' })
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : 'Failed to delete room.')
    }
  }

  function handleExportMarkdown() {
    if (!activeRoom || messages.length === 0) return
    const lines = [
      `# ${activeRoom.name}`,
      '',
      ...messages.map((m) => `### ${m.senderName} (${m.role})\n\n${m.content}\n`),
    ]
    const blob = new Blob([lines.join('\n')], { type: 'text/markdown;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = url
    a.download = `${activeRoom.name.replace(/^#/, '') || 'chat'}.md`
    a.click()
    URL.revokeObjectURL(url)
  }

  async function handleClearRoom() {
    if (!activeRoom) return
    // Held in an object because the write happens inside the action callback: the notice is shown
    // once the dialog is gone - writing it while the dialog is still up, with its own "Working…"
    // status, is a live-region change the screen reader may never announce (1076 AC3).
    // `closed` says whether the dialog was dismissed while the request was still running: ConfirmDialog
    // settles confirm() early in that case (ConfirmDialog.tsx cancel()), so the code below would otherwise
    // read a notice that is still null and the warning would be lost.
    const answer: { notice: { text: string; tone: 'success' | 'warning' } | null; closed: boolean } = { notice: null, closed: false }
    await confirm({
      title: `Delete the history of ${activeRoom.name}?`,
      message: 'It cannot be undone.',
      details: [
        'All its messages',
        'Its pending approvals',
        'The room memory (summary and indexed chunks)',
      ],
      confirmLabel: 'Delete history',
      // Asked inside the action, so it runs only after the delete itself was confirmed, and
      // before the request: the names are the snapshot the server may remove (#598).
      action: async () => {
        const backupCopyNames = await askAboutBackupCopies()
        const notice = await runRoomAction(() => clearMessages(backupCopyNames), 'Failed to clear room messages.')
        answer.notice = notice
        // The dialog is already gone, so nothing after `await confirm` will show this any more.
        if (answer.closed) setRoomActionNotice(notice)
      },
    })
    answer.closed = true
    if (answer.notice) setRoomActionNotice(answer.notice)
  }

  // A search is a jump, so it reads the whole loaded history; the plain transcript shows a window of it.
  const isSearching = searchQuery.trim() !== ''
  // How many pages the window is offset from the newest loaded message; 0 shows the newest page. The room it belongs
  // to is part of the state rather than reset from an effect, so switching rooms restarts the reading position on the
  // render that switches them: no second render, and no offset carried over from the room that was just left.
  const [transcriptOffset, setTranscriptOffset] = useState<{ roomId: string; pages: number }>({
    roomId: activeRoomId ?? '',
    pages: 0,
  })
  const transcriptSlides = transcriptOffset.roomId === (activeRoomId ?? '') ? transcriptOffset.pages : 0

  // Every click that brings in a page moves the window one page older: that reveals the page the fetch just
  // prepended while keeping the page the user was reading in view, which is what lets the browser preserve the
  // scroll position. The slide waits for the request (issue 687): a failed fetch added nothing, so sliding would have
  // moved the reader a page into messages that never arrived, behind an error banner. When there is nothing left
  // to fetch the click is a pure slide over already-loaded history, so it applies at once.
  const handleLoadOlder = useCallback(async () => {
    if (isLoadingOlder) return
    const slide = () =>
      setTranscriptOffset((current) => ({
        roomId: activeRoomId ?? '',
        pages: (current.roomId === (activeRoomId ?? '') ? current.pages : 0) + 1,
      }))
    if (!hasOlder) {
      slide()
      return
    }
    if (await loadOlder()) slide()
  }, [activeRoomId, hasOlder, isLoadingOlder, loadOlder])

  const jumpToNewest = useCallback(() => {
    setTranscriptOffset({ roomId: activeRoomId ?? '', pages: 0 })
    scrollToBottom()
  }, [activeRoomId, scrollToBottom])

  const transcriptWindowBounds = useMemo(
    () => transcriptWindow({ loaded: messages.length, slides: transcriptSlides }),
    [messages.length, transcriptSlides],
  )

  const timeline = useMemo(() => {
    const q = searchQuery.trim().toLowerCase()
    // The window bounds what is mounted; a search reads the whole loaded history because it is a jump.
    const mountedMessages = q ? messages : messages.slice(transcriptWindowBounds.start, transcriptWindowBounds.end)
    const filteredMessages = q
      ? mountedMessages.filter(
          (m) => m.content.toLowerCase().includes(q) || m.senderName.toLowerCase().includes(q),
        )
      : mountedMessages

    const items = [
      ...filteredMessages.map((msg, idx) => ({
        kind: 'message' as const,
        key: `msg-${msg.id}`,
        timestamp: Date.parse(msg.createdAt) || 0,
        order: idx,
        msg,
      })),
      ...approvals.map((approval, idx) => ({
        kind: 'approval' as const,
        key: `approval-${approval.id}`,
        timestamp: Date.parse(approval.createdAt) || 0,
        order: filteredMessages.length + idx,
        approval,
      })),
    ]
    items.sort((a, b) => (a.timestamp !== b.timestamp ? a.timestamp - b.timestamp : a.order - b.order))
    return { items, matchingMessageCount: q ? filteredMessages.length : 0 }
  }, [messages, transcriptWindowBounds, approvals, searchQuery])

  const { replyAnnouncement, approvalAnnouncement } = useChatAnnouncements({
    activeRoomId,
    messages,
    approvals,
    isLoading,
    isStreaming,
    connectionLost,
  })

  const lastUserMessage = useMemo(() => messages.findLast((m) => m.role === 'user'), [messages])
  const lastUserMessageId = lastUserMessage?.id
  const combinedError = pageError ?? chatError ?? copyError

  return (
    <div className="flex h-dvh flex-col bg-white text-slate-900 sm:flex-row">
      <a href="#conversation" className="maf-skip-link">Skip to conversation</a>
      <RoomSidebar
        rooms={rooms}
        activeRoomId={activeRoomId}
        allBots={allBots}
        onSelectRoom={handleSelectRoom}
        onSelectBot={(botId) => void handleSelectBot(botId)}
        onEditRoom={(roomId) => navigate(`/settings?tab=rooms&editRoomId=${encodeURIComponent(roomId)}`)}
        onArchiveRoom={(roomId, isArchived) => void handleArchiveRoom(roomId, isArchived)}
        onDeleteRoom={(roomId) => void handleDeleteRoom(roomId)}
        pendingApprovals={pendingApprovals}
        workspaceStatus={workspaceStatus}
        runningRoomId={isStreaming ? activeRoomId : null}
        turboManaged={turbo.isLocked}
        onRetryWorkspace={() => { setPageError(null); setWorkspaceStatus('loading'); setWorkspaceReload((n) => n + 1) }}
      />

      <div className="flex min-h-0 min-w-0 flex-1 flex-col">
        <header className="flex flex-wrap items-center justify-between gap-x-3 gap-y-2 border-b border-slate-200 px-4 py-3 lg:px-6 short:py-1">
          <div className="flex min-w-0 flex-wrap items-center gap-3">
            <div>
              <h1 className="text-base font-semibold text-slate-900">
                {activeRoom ? activeRoom.name : 'Asterly'}
              </h1>
              {activeRoom?.isDirect && activeRoom.bots[0]?.roleDescription && (
                <p className="text-xs text-slate-500">{activeRoom.bots[0].roleDescription}</p>
              )}
              {activeRoom?.rules?.trim() && (
                <details className="mt-0.5 max-w-xl text-xs text-slate-600">
                  <summary className="cursor-pointer select-none font-medium text-indigo-700">Room rules</summary>
                  <p className="mt-1 whitespace-pre-wrap rounded-md bg-slate-50 p-2">{activeRoom.rules.trim()}</p>
                </details>
              )}
            </div>
            {activeRoom && <RoomBotStack bots={activeRoom.bots} agentActivities={agentActivities} />}
            {orchestratorStatus && (
              <span role="status" className="rounded-full bg-indigo-50 px-2.5 py-0.5 text-xs font-medium text-indigo-700">
                {orchestratorStatus}
              </span>
            )}
            {activeRoom && <AutomationStatusPill roomId={activeRoomId} />}
          </div>

          <div className="flex min-w-0 flex-wrap items-center gap-2">
            {activeRoom && (
              <>
                <div className="relative hidden items-center gap-2 sm:flex">
                  <Search className="pointer-events-none absolute top-1/2 left-2.5 h-3.5 w-3.5 -translate-y-1/2 text-slate-400" />
                  <input
                    type="search"
                    value={searchQuery}
                    onChange={(e) => setSearchQuery(e.target.value)}
                    placeholder="Filter messages..."
                    aria-label="Filter messages"
                    aria-controls="conversation"
                    className="w-40 rounded-lg border border-slate-200 py-1 pr-2.5 pl-8 text-xs text-slate-700 placeholder:text-slate-400 focus:border-indigo-500"
                  />
                  {isSearching && (
                    <span
                      role="status"
                      aria-live="polite"
                      aria-label="Message filter results"
                      className="whitespace-nowrap text-xs text-slate-500"
                    >
                      {timeline.matchingMessageCount} matching {timeline.matchingMessageCount === 1 ? 'message' : 'messages'}
                    </span>
                  )}
                </div>
                <TurboModeControl turbo={turbo} />
                <button
                  type="button"
                  onClick={() => setIsMoreOpen((open) => !open)}
                  aria-expanded={isMoreOpen}
                  aria-controls="chat-more-actions"
                  className="inline-flex items-center gap-1 rounded-lg border border-slate-200 px-2.5 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 sm:hidden"
                >
                  More
                </button>
                <div
                  id="chat-more-actions"
                  className={`${isMoreOpen ? 'flex' : 'hidden'} w-full flex-wrap items-center gap-2 sm:contents`}
                >
                <button
                  type="button"
                  onClick={() => activeRoom && void handleToggleTurboAudit(activeRoom.id)}
                  aria-expanded={isTurboAuditOpen && turboAuditRoomId === activeRoom.id}
                  title="Open Turbo Log"
                  className="inline-flex items-center gap-1 rounded-lg border border-slate-200 px-2.5 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50"
                >
                  <Activity className="h-3.5 w-3.5" />
                  Turbo Log
                </button>
                <button
                  type="button"
                  onClick={handleExportMarkdown}
                  disabled={messages.length === 0}
                  title="Export chat as Markdown"
                  className="inline-flex items-center gap-1 rounded-lg border border-slate-200 px-2.5 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-40"
                >
                  <Download className="h-3.5 w-3.5" />
                  Export
                </button>
                <button
                  type="button"
                  onClick={() => void handleClearRoom()}
                  disabled={messages.length === 0 || isStreaming}
                  title="Clear room messages"
                  className="inline-flex items-center gap-1 rounded-lg border border-slate-200 px-2.5 py-1.5 text-xs font-medium text-slate-700 hover:border-rose-200 hover:bg-rose-50 hover:text-rose-700 disabled:opacity-40"
                >
                  <Eraser className="h-3.5 w-3.5" />
                  Clear
                </button>
                </div>
              </>
            )}
            <Link
              to="/wiki"
              className={`${activeRoom && !isMoreOpen ? 'hidden sm:inline-flex' : 'inline-flex'} items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50`}
            >
              <BookOpen className="h-3.5 w-3.5" />
              Wiki
            </Link>
            <Link
              to="/settings"
              className={`${activeRoom && !isMoreOpen ? 'hidden sm:inline-flex' : 'inline-flex'} items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50`}
            >
              <Settings className="h-3.5 w-3.5" />
              Settings
            </Link>
          </div>
        </header>

        {isTurboAuditOpen && turboAuditRoomId === activeRoom?.id && (
          <TurboLogPanel
            entries={turboAuditEntries}
            error={turboAuditError}
            onRefresh={() => activeRoom && void loadTurboAudit(activeRoom.id)}
            onClose={() => setIsTurboAuditOpen(false)}
          />
        )}

        <div role="status" aria-label="Reply announcements" className="sr-only">
          {replyAnnouncement.roomId === activeRoomId ? replyAnnouncement.text : ''}
        </div>
        <div role="status" aria-live="assertive" aria-label="Approval announcements" className="sr-only">
          {approvalAnnouncement.roomId === activeRoomId ? approvalAnnouncement.text : ''}
        </div>

        <main id="conversation" aria-label="Conversation" tabIndex={0} ref={viewportRef} onScroll={handleScroll} className="maf-conversation relative min-h-0 flex-1 overflow-y-auto px-4 py-4 sm:px-6 short:py-1">
          <div ref={contentRef} className="space-y-4">
          {(hasOlder || !transcriptWindowBounds.atOldest) && (
            <div className="flex justify-center">
              <button
                type="button"
                onClick={() => void handleLoadOlder()}
                disabled={isLoadingOlder}
                aria-busy={isLoadingOlder}
                className="rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
              >
                {isLoadingOlder ? 'Loading older messages...' : 'Load older messages'}
              </button>
            </div>
          )}
          {!transcriptWindowBounds.atNewest && !isSearching && (
            <div className="flex justify-center">
              <button
                type="button"
                onClick={jumpToNewest}
                className="rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50"
              >
                Jump to newest messages
              </button>
            </div>
          )}
          {mentionHint && (
            <div role="status" className="rounded-lg border border-amber-200 bg-amber-50 px-4 py-2 text-xs text-amber-800">
              {mentionHint}
            </div>
          )}
          {combinedError && (
            <div role="alert" className="rounded-lg border border-rose-200 bg-rose-50 px-4 py-2 text-xs text-rose-700">
              {combinedError}
              {roomBusy && !pageError && (
                <button
                  type="button"
                  onClick={() => void replaceRun()}
                  aria-label="Replace the running run with this message"
                  className="ml-2 rounded border border-rose-300 px-2 py-0.5 font-semibold hover:bg-rose-100 focus-visible:outline-2 focus-visible:outline-rose-600"
                >
                  Replace run
                </button>
              )}
              {!pageError && chatError && /^LLM endpoint '.*' is unreachable/.test(chatError) && (
                <>
                  <Link
                    to="/settings?tab=endpoints"
                    className="ml-2 rounded border border-rose-300 px-2 py-0.5 font-semibold hover:bg-rose-100 focus-visible:outline-2 focus-visible:outline-rose-600"
                  >
                    Open endpoint settings
                  </Link>
                  {lastUserMessage && (
                    <button
                      type="button"
                      onClick={() => void sendMessage(lastUserMessage.content)}
                      className="ml-2 rounded border border-rose-300 px-2 py-0.5 font-semibold hover:bg-rose-100 focus-visible:outline-2 focus-visible:outline-rose-600"
                    >
                      Retry
                    </button>
                  )}
                </>
              )}
            </div>
          )}
          {/* Issue 1076: mounted all the time and empty by default, because a node inserted *with* its
              text is not reliably announced; changing the text of an existing live region is. It carries
              no styling while there is nothing to say, so the transcript looks exactly as it did. */}
          <p
            role="status"
            aria-label="Room action results"
            className={
              roomActionNotice
                ? roomActionNotice.tone === 'warning'
                  ? 'rounded-lg border border-amber-200 bg-amber-50 px-4 py-2 text-xs text-amber-800'
                  : 'rounded-lg border border-emerald-200 bg-emerald-50 px-4 py-2 text-xs text-emerald-800'
                : 'sr-only'
            }
          >
            {roomActionNotice?.text ?? ''}
          </p>

          {runNotice && (
            <div
              role="status"
              aria-label="Run stopped"
              className="rounded-lg border border-amber-200 bg-amber-50 px-4 py-2 text-xs text-amber-800"
            >
              <span className="font-semibold">Run stopped: </span>
              {runNotice}
            </div>
          )}

          {turboEscalation && (
            <div role="status" aria-live="polite" className="flex items-center justify-between gap-3 rounded-lg border border-amber-300 bg-amber-50 px-4 py-2 text-xs text-amber-900">
              <span className="inline-flex items-center gap-2">
                <ShieldAlert className="h-4 w-4 shrink-0" />
                Turbo Mode blocked a tool call: {turboEscalation.reason}
              </span>
              <button
                type="button"
                onClick={() => {
                  const approvalCard = document.getElementById(`approval-${turboEscalation.approvalId}`)
                  approvalCard?.scrollIntoView({ behavior: 'instant', block: 'center' })
                  approvalCard?.focus()
                }}
                className="shrink-0 rounded border border-amber-400 px-2 py-1 font-semibold hover:bg-amber-100 focus-visible:outline-2 focus-visible:outline-amber-700"
              >
                Review
              </button>
            </div>
          )}

          {isLoading && (
            <p className="text-sm text-slate-500">Loading room history...</p>
          )}

          {!isLoading && isSearching && messages.length > 0 && timeline.matchingMessageCount === 0 && (
            <div className="flex flex-col items-center justify-center gap-2 py-8 text-sm text-slate-500">
              <p>No messages match "{searchQuery.trim()}".</p>
              <button
                type="button"
                onClick={() => setSearchQuery('')}
                className="rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 focus-visible:outline-2 focus-visible:outline-indigo-600"
              >
                Clear filter
              </button>
            </div>
          )}

          {!isLoading && messages.length === 0 && approvals.length === 0 && (
            <div className="flex h-full flex-col items-center justify-center gap-3 text-sm text-slate-500">
              <p>Start a conversation or @mention a bot to begin.</p>
              {workspaceStatus === 'ready' && <FirstRunGuide botCount={allBots.length} roomCount={rooms.length} />}
              {activeRoom && activeRoom.bots.length > 0 && (
                <div role="group" aria-label="Bots in this room" className="grid w-full max-w-xl gap-2 sm:grid-cols-2">
                  {activeRoom.bots.slice(0, 6).map((bot) => (
                    <button
                      key={bot.id}
                      type="button"
                      onClick={() => {
                        setInputValue((current) => (current.trim() === '' ? `@${bot.name} ` : `${current.trimEnd()} @${bot.name} `))
                        inputRef.current?.focus()
                      }}
                      className="rounded-lg border border-slate-200 bg-white px-3 py-2 text-left hover:bg-slate-50 focus-visible:outline-2 focus-visible:outline-indigo-600"
                    >
                      <span className="block font-medium text-slate-800">@{bot.name}</span>
                      {bot.roleDescription && <span className="block text-xs text-slate-500">{bot.roleDescription}</span>}
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}

          {timeline.items.map((item) => {
            if (item.kind === 'approval') {
              const { approval } = item
              const meta = approval.botDefinitionId
                ? botLookup.get(approval.botDefinitionId)
                : undefined
              return (
                <ApprovalCard
                  key={item.key}
                  approval={approval}
                  avatarIcon={meta?.avatarIcon}
                  avatarColor={meta?.avatarColor}
                  onResolve={resolveApprovalItem}
                />
              )
            }

            return (
              <ChatMessage
                key={item.key}
                msg={item.msg}
                meta={item.msg.botDefinitionId ? botLookup.get(item.msg.botDefinitionId) : undefined}
                lastUserMessage={lastUserMessage}
                isLastUserMessage={item.msg.id === lastUserMessageId}
                isStreaming={isStreaming}
                copied={copiedMessageId === item.msg.id}
                onCopy={copyMessage}
                onSend={sendMessage}
                onResend={resendUndelivered}
                onEditQueued={editQueuedUserMessage}
                onDeleteQueued={removeQueuedUserMessage}
              />
            )
          })}

          </div>
        </main>

        <footer className="relative border-t border-slate-200 bg-white px-4 py-3 sm:px-6 short:py-1">
          {!isFollowing && (
            <button type="button" onClick={scrollToBottom} className="mb-2 inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-700 shadow-xs">
              <ArrowDown className="h-4 w-4" aria-hidden="true" />
              Scroll to bottom
            </button>
          )}
          {isStreaming && <AgentActivityBar agentActivities={agentActivities} orchestratorStatus={orchestratorStatus} />}
          {mentionQuery !== null && mentionCandidates.length > 0 && (
            <MentionList candidates={mentionCandidates} highlightedIndex={highlightedMentionIndex} onPick={insertMention} />
          )}

          {activeRoom?.turboModeEnabled && !turbo.bannerHidden && (
            // #923: the room flag is the *requested* state; TurboModePolicy clamps it with the managed allowlist, so a
            // stored yes under `TurboMode:Allowed=false` runs nothing unsupervised. The strip stays visible so the stale
            // flag is not hidden, and its wording follows the confirmed lock - an unknown (pending/failed) answer is
            // not reported as managed, per the no-claims-from-an-absent-answer rule in #830.
            <TurboBanner managed={turbo.isLocked} onTurnOff={() => void turbo.toggle()} onHide={turbo.hideBanner} />
          )}

          <form onSubmit={handleSubmit} className="flex flex-wrap items-end gap-2 sm:flex-nowrap short:flex-nowrap">
            <label
              title="Attach text or code file"
              className={`relative inline-flex h-11 short:h-8 shrink-0 cursor-pointer items-center justify-center rounded-xl border border-slate-300 px-3 text-slate-600 hover:bg-slate-50 ${
                !activeRoom ? 'pointer-events-none opacity-50' : ''
              }`}
            >
              <Paperclip className="h-4 w-4" />
              <input
                type="file"
                aria-label="Attach text or code file"
                className="absolute inset-0 w-full cursor-pointer opacity-0"
                accept=".txt,.md,.json,.ts,.tsx,.cs,.py,.log,.yaml,.yml,.xml"
                disabled={!activeRoom}
                onChange={async (e) => {
                  const file = e.target.files?.[0]
                  if (!file) return
                  if (file.size > 1_048_576) {
                    window.alert('Attached file exceeds the 1 MB size limit.')
                    e.target.value = ''
                    return
                  }
                  try {
                    const text = await file.text()
                    const clipped = text.length > 8000 ? `${text.slice(0, 8000)}\n...[truncated]` : text
                    setInputValue((prev) =>
                      `${prev ? `${prev}\n\n` : ''}[Attached: ${file.name}]\n\`\`\`\n${clipped}\n\`\`\``,
                    )
                  } catch {
                    window.alert('Failed to read the selected file.')
                  } finally {
                    e.target.value = ''
                  }
                }}
              />
            </label>
            <textarea
              ref={inputRef}
              aria-label="Message"
              aria-autocomplete="list"
              aria-controls={mentionCandidates.length > 0 ? 'bot-mentions' : undefined}
              aria-activedescendant={mentionCandidates.length > 0 ? `mention-${mentionCandidates[highlightedMentionIndex]?.id ?? mentionCandidates[0].id}` : undefined}
              rows={1}
              aria-invalid={inputValue.length > MAX_MESSAGE_LENGTH ? true : undefined}
              aria-describedby={inputValue.length >= MESSAGE_COUNTER_THRESHOLD ? 'message-length-hint' : undefined}
              value={inputValue}
              onChange={(e) => handleInputChange(e.target.value)}
              onKeyDown={handleKeyDown}
              placeholder={
                activeRoom
                  ? activeRoom.isDirect
                    ? `Message ${activeRoom.name}...`
                    : activeRoom.mentionOnly
                      ? `Message ${activeRoom.name} (replies only to @mentions: start with @bot)...`
                      : `Message ${activeRoom.name} (use @bot to mention)...`
                  : 'Select a room or bot...'
              }
              disabled={!activeRoom}
              className="order-first max-h-32 min-h-11 short:min-h-8 min-w-0 basis-full resize-none rounded-xl sm:order-none sm:basis-0 sm:flex-1 short:order-none short:basis-0 short:flex-1 border border-slate-300 px-3.5 py-2 text-sm text-slate-900 placeholder:text-slate-400 focus:border-indigo-500 disabled:bg-slate-50"
            />

            {isStreaming && (
              <button
                type="button"
                onClick={stopRun}
                className="inline-flex h-10 short:h-8 shrink-0 items-center gap-1.5 whitespace-nowrap rounded-xl bg-rose-600 px-4 text-sm font-medium text-white hover:bg-rose-700"
              >
                <Square className="h-3.5 w-3.5 fill-current" />
                Stop
              </button>
            )}
            <button
              type="submit"
              disabled={!activeRoom || !inputValue.trim() || inputValue.length > MAX_MESSAGE_LENGTH}
              title={isStreaming ? 'Send now: the bots read it at the start of their next turn (Enter)' : undefined}
              className="inline-flex h-10 short:h-8 shrink-0 items-center gap-1.5 whitespace-nowrap rounded-xl bg-indigo-600 px-4 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-50"
            >
              <Send className="h-3.5 w-3.5" />
              Send
            </button>
            {isStreaming && (
              <button
                type="button"
                disabled={!activeRoom || !inputValue.trim() || inputValue.length > MAX_MESSAGE_LENGTH}
                title="Hold this message and send it when the run ends (Ctrl+Enter)"
                aria-keyshortcuts="Control+Enter"
                onClick={() => void handleSubmit(undefined, true)}
                className="inline-flex h-10 short:h-8 shrink-0 items-center gap-1.5 whitespace-nowrap rounded-xl border border-slate-300 px-3 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
              >
                Queue for later
              </button>
            )}
          </form>
          {deferredMessages.length > 0 && (
            <ul aria-label="Messages queued for later" className="mt-2 space-y-1">
              {deferredMessages.map((m) => (
                <li key={m.id} className="flex items-center gap-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-1.5 text-xs text-slate-700">
                  <span className="min-w-0 flex-1 truncate">{m.content}</span>
                  <button
                    type="button"
                    title="Edit queued message"
                    aria-label={`Edit queued message: ${m.content.slice(0, 40)}`}
                    onClick={() => {
                      // No second editor: the text goes back to the composer, and an unsent draft is kept by appending.
                      cancelDeferred(m.id)
                      setInputValue((current) =>
                        current.trim() === '' ? m.content : `${current.trimEnd()}\n\n${m.content}`,
                      )
                      inputRef.current?.focus()
                    }}
                    className="rounded p-0.5 text-slate-500 hover:bg-slate-200 hover:text-slate-800"
                  >
                    <Pencil className="h-3 w-3" />
                  </button>
                  <button
                    type="button"
                    aria-label={`Cancel queued message: ${m.content.slice(0, 40)}`}
                    onClick={() => cancelDeferred(m.id)}
                    className="rounded p-0.5 text-slate-500 hover:bg-slate-200 hover:text-slate-800"
                  >
                    <X className="h-3 w-3" />
                  </button>
                </li>
              ))}
            </ul>
          )}
          {inputValue.length >= MESSAGE_COUNTER_THRESHOLD && (
            <p
              id="message-length-hint"
              role="status"
              className={`mt-1.5 pl-12 text-caption ${inputValue.length > MAX_MESSAGE_LENGTH ? 'text-rose-700' : 'text-slate-500'}`}
            >
              {inputValue.length > MAX_MESSAGE_LENGTH
                ? `${(inputValue.length - MAX_MESSAGE_LENGTH).toLocaleString('en-US')} ${inputValue.length - MAX_MESSAGE_LENGTH === 1 ? 'character' : 'characters'} over the limit of ${MAX_MESSAGE_LENGTH.toLocaleString('en-US')}.`
                : `${(MAX_MESSAGE_LENGTH - inputValue.length).toLocaleString('en-US')} characters left.`}
            </p>
          )}
          <p className="mt-1.5 pl-12 text-caption text-slate-400 short:hidden">
            Tip: include <code className="font-mono text-slate-500">@wiki</code> and a topic to add matching wiki pages to the chat context.{' '}
            <button
              type="button"
              onClick={() => setIsShortcutsOpen(true)}
              className="underline hover:text-slate-700 focus-visible:outline-2 focus-visible:outline-indigo-600"
            >
              Keyboard shortcuts
            </button>
          </p>
        </footer>
        {isShortcutsOpen && <KeyboardShortcutsDialog onClose={() => setIsShortcutsOpen(false)} />}
      </div>
    </div>
  )
}
