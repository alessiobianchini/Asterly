import { FirstRunGuide } from '../components/FirstRunGuide'
import { KeyboardShortcutsDialog } from '../components/KeyboardShortcutsDialog'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { Activity, ArrowDown, BookOpen, Download, Eraser, Paperclip, Pencil, Search, Send, Settings, ShieldAlert, Square, X, Zap } from 'lucide-react'
import {
  fetchAuditEntries,
  fetchBots,
  fetchRooms,
  archiveRoom,
  deleteRoom,
  openDirectRoom,
  updateRoomTurboMode,
} from '../api/client'
import { ApprovalCard } from '../components/ApprovalCard'
import { AgentActivityBar } from '../components/AgentActivityBar'
import { AutomationStatusPill } from '../components/AutomationStatusPill'
import { ChatMessage } from '../components/ChatMessage'
import { MentionList } from '../components/MentionList'
import { RoomBotStack } from '../components/RoomBotStack'
import { TurboBanner } from '../components/TurboBanner'
import { useTurboBannerHidden } from '../hooks/useTurboBannerHidden'
import { MAX_MESSAGE_LENGTH, MESSAGE_COUNTER_THRESHOLD } from '../chatLimits'
import { transcriptWindow } from '../transcriptWindow'
import { RoomSidebar } from '../components/RoomSidebar'
import { useConfirm } from '../components/ui/ConfirmDialog/useConfirm'
import { usePendingApprovals } from '../hooks/usePendingApprovals'
import { useRoomChat } from '../hooks/useRoomChat'
import { useBackupErasureOption } from '../hooks/useBackupErasureOption'
import { useLockedSettings, turboModeIsLocked } from '../hooks/useLockedSettings'
import { TURBO_LOCK_KEY, describeLockedSetting } from '../components/settings/settingsLocks'
import { ManagedSettingBadge } from '../components/settings/ManagedSettingBadge'
import { useChatAutoScroll } from '../hooks/useChatAutoScroll'
import { useDocumentTitle } from '../hooks/useDocumentTitle'
import type { AuditEntryResponse, BotResponse, RoomResponse } from '../types/api'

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
  const [roomActionNotice, setRoomActionNotice] = useState<string | null>(null)
  const [turboAuditEntries, setTurboAuditEntries] = useState<AuditEntryResponse[]>([])
  const [turboAuditError, setTurboAuditError] = useState<string | null>(null)
  const [turboAuditRoomId, setTurboAuditRoomId] = useState<string | null>(null)
  const [isTurboAuditOpen, setIsTurboAuditOpen] = useState(false)
  const inputRef = useRef<HTMLTextAreaElement | null>(null)
  const { viewportRef, contentRef, handleScroll, scrollToBottom, isFollowing } = useChatAutoScroll(activeRoomId)
  const turboAuditRequestId = useRef(0)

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

  async function runRoomAction(action: () => Promise<void>, fallbackMessage: string) {
    setPageError(null)
    try {
      await action()
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : fallbackMessage)
    }
  }

  const [turboAnnouncement, setTurboAnnouncement] = useState('')
  const { hidden: turboBannerHidden, hide: hideTurboBanner, show: showTurboBanner } = useTurboBannerHidden(activeRoom?.id ?? '')
  // #918: Turbo removes every approval gate, so an organization that pinned TurboMode:Allowed=false must own that
  // switch. The lock comes from the backend's own answer (GET /api/app-settings), never guessed here (#830): while
  // the read has not answered the control is inert rather than optimistically on, and when it failed the surface
  // says so with a retry instead of presenting a plainly editable permission.
  const locks = useLockedSettings()
  const turboIsLocked = turboModeIsLocked(locks)
  // Unknown answer (still reading, or a failed read) keeps the control inert rather than optimistically editable.
  const turboLockUnknown = locks.pending || locks.failed
  // Only turning Turbo *on* is the privileged action. Turning it off always reduces what runs unsupervised, so a
  // withheld answer must not strand a room that is already running (#922 review); a *confirmed* lock keeps the toggle
  // inert in both directions per #918, and its way out is the banner's Turn off, which the backend always permits.
  const turboInert = turboIsLocked || (turboLockUnknown && !activeRoom?.turboModeEnabled)
  // Review finding on #924 (F1): TurboModePolicy.Effective = roomTurboModeEnabled && IsAllowed, so a room whose stored
  // flag survived an organization pin runs nothing unsupervised. The control must report what is in effect, otherwise
  // an aria-pressed="true" toggle sits next to copy saying the organization disabled it.
  const turboEffective = Boolean(activeRoom?.turboModeEnabled) && !turboIsLocked
  const turboManagedReason = describeLockedSetting(TURBO_LOCK_KEY).reason
  // #924 review (UX finding 2): under a confirmed lock this toggle is inert in both directions, so the note has to name
  // the control that still clears the flag - the banner's Turn off. Only point at it when that banner is rendered.
  const turboExitHint =
    activeRoom?.turboModeEnabled && !turboBannerHidden ? ' Use "Turn off" in the Turbo Mode warning below.' : ''

  const handleToggleTurboMode = useCallback(async () => {
    if (!activeRoom) return
    const enabling = !activeRoom.turboModeEnabled
    // #918: the shortcut shares this entry point with the button, so the managed check lives here - guarding only
    // the markup would leave Ctrl+Shift+T flipping a permission the organization withdrew. Fail-closed for *enabling*
    // while the answer is pending or failed: unlike a text field, this control removes every approval gate, so an
    // unknown answer must not default to "allowed". Turning it *off* stays allowed in that state, because it can only
    // reduce what runs unsupervised and the control above is rendered enabled - refusing silently would be worse.
    // #924 F2: the off direction stays available even under a confirmed lock - RoomsEndpoints refuses only
    // `enabled && !IsAllowed`, because forbidding the way out would itself lock a room into the state it forbids.
    if (turboIsLocked && enabling) {
      setTurboAnnouncement(`Turbo Mode is managed by your organization. ${turboManagedReason}`)
      return
    }
    if (turboLockUnknown && enabling) {
      setTurboAnnouncement('The managed state of Turbo Mode is not available yet.')
      return
    }
    // Turbo removes every approval gate (decision 0008): turning it on takes a deliberate yes, turning it off does not.
    if (enabling) {
      const enabled = await confirm({
        title: `Turn on Turbo Mode in ${activeRoom.name}?`,
        message: 'Every tool call (terminal commands, file edits, GitHub actions) will run without approval.',
        confirmLabel: 'Turn on Turbo Mode',
      })
      if (!enabled) return
    }
    setPageError(null)
    try {
      const updated = await updateRoomTurboMode(activeRoom.id, enabling)
      setRooms((prev) => prev.map((room) => room.id === updated.id ? updated : room))
      // A fresh Turbo session shows the warning again, even if the strip was hidden during the last one.
      if (enabling) showTurboBanner()
      setTurboAnnouncement(updated.turboModeEnabled ? 'Turbo Mode is on: tools run without approval.' : 'Turbo Mode is off.')
    } catch (err: unknown) {
      setPageError(err instanceof Error ? err.message : 'Failed to update Turbo Mode.')
    }
    // The lock flags are read inside the handler (the shortcut shares it), so they belong in the dependencies: a
    // stale closure would keep answering with the pre-read "pending" verdict after the read has resolved.
  }, [activeRoom, confirm, showTurboBanner, turboIsLocked, turboLockUnknown, turboManagedReason])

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

  async function loadTurboAudit(roomId: string) {
    const requestId = ++turboAuditRequestId.current
    setTurboAuditError(null)
    try {
      const entries = await fetchAuditEntries(roomId)
      if (requestId !== turboAuditRequestId.current) return
      setTurboAuditEntries(entries.filter((entry) =>
        entry.action.startsWith('turbo.'),
      ))
    } catch (err: unknown) {
      if (requestId !== turboAuditRequestId.current) return
      setTurboAuditError(err instanceof Error ? err.message : 'Failed to load Turbo Log.')
    }
  }

  async function handleToggleTurboAudit() {
    if (!activeRoom) return
    const isVisibleForActiveRoom = isTurboAuditOpen && turboAuditRoomId === activeRoom.id
    const shouldOpen = !isVisibleForActiveRoom
    setIsTurboAuditOpen(shouldOpen)
    if (shouldOpen) {
      setTurboAuditRoomId(activeRoom.id)
      await loadTurboAudit(activeRoom.id)
    }
  }

  async function handleSelectBot(botId: string) {
    setPageError(null)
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
      setRoomActionNotice(`Room "${updated.name}" ${isArchived ? 'archived' : 'unarchived'}.`)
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
      await deleteRoom(roomId, backupCopyNames)
      const remainingRooms = rooms.filter((room) => room.id !== roomId)
      const fallbackRoom =
        remainingRooms.find((room) => !room.isDirect && !room.isArchived) ??
        remainingRooms.find((room) => !room.isArchived) ??
        remainingRooms[0]
      setRooms(remainingRooms)
      setActiveRoomId((current) => current === roomId ? fallbackRoom?.id ?? null : current)
      setRoomActionNotice('Room deleted.')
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
        await runRoomAction(() => clearMessages(backupCopyNames), 'Failed to clear room messages.')
      },
    })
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

  // Screen readers: announce a finished bot reply (never every streamed token) and each new pending approval once.
  // History that was already on screen when the room opened is not announced.
  const [replyAnnouncement, setReplyAnnouncement] = useState<{ roomId: string | null; text: string }>({ roomId: null, text: '' })
  const [approvalAnnouncement, setApprovalAnnouncement] = useState<{ roomId: string | null; text: string }>({ roomId: null, text: '' })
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
        onSelectRoom={setActiveRoomId}
        onSelectBot={(botId) => void handleSelectBot(botId)}
        onEditRoom={(roomId) => navigate(`/settings?tab=rooms&editRoomId=${encodeURIComponent(roomId)}`)}
        onArchiveRoom={(roomId, isArchived) => void handleArchiveRoom(roomId, isArchived)}
        onDeleteRoom={(roomId) => void handleDeleteRoom(roomId)}
        pendingApprovals={pendingApprovals}
        workspaceStatus={workspaceStatus}
        runningRoomId={isStreaming ? activeRoomId : null}
        turboManaged={turboIsLocked}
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
                <button
                  type="button"
                  aria-pressed={turboEffective}
                  aria-keyshortcuts="Control+Shift+T"
                  aria-disabled={turboInert ? true : undefined}
                  disabled={turboInert}
                  aria-describedby={turboIsLocked ? 'turbo-mode-description turbo-managed-note' : 'turbo-mode-description'}
                  onClick={() => void handleToggleTurboMode()}
                  title={turboIsLocked
                    ? undefined
                    : 'Turbo Mode: every tool call runs without approval, no supervisor (Ctrl+Shift+T)'}
                  className={`inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1.5 text-xs font-medium focus-visible:outline-2 focus-visible:outline-indigo-600 disabled:cursor-not-allowed disabled:opacity-50 ${
                    turboEffective
                      ? 'border-amber-300 bg-amber-50 text-amber-800'
                      : 'border-slate-200 text-slate-700 hover:bg-slate-50'
                  }`}
                >
                  <Zap className="h-3.5 w-3.5" />
                  Turbo{' '}
                  <span
                    className={`rounded px-1.5 py-0.5 text-micro font-bold tracking-wide ${
                      turboEffective
                        ? 'bg-amber-200 text-amber-900'
                        : 'bg-slate-100 text-slate-600'
                    }`}
                  >
                    {turboEffective ? 'ON' : 'OFF'}
                  </span>
                </button>
                {/* #918: the reason sits next to the control as text, never only in a tooltip - a disabled button
                    takes neither pointer nor keyboard focus, so a tooltip would be unreachable. One visible <p>
                    carries the marker and the sentence, and is named in aria-describedby above. */}
                {turboIsLocked && (
                  <p id="turbo-managed-note" className="text-xs text-slate-500">
                    <ManagedSettingBadge label="Managed by your organization" keyName={TURBO_LOCK_KEY} className="mr-1.5" />
                    {turboManagedReason}
                    {turboExitHint}
                  </p>
                )}
                {locks.pending && !turboIsLocked && (
                  <p
                    role="status"
                    aria-label="Turbo Mode managed state"
                    className="text-xs text-slate-500"
                  >
                    Checking whether your organization manages Turbo Mode…
                  </p>
                )}
                {locks.failed && !turboIsLocked && (
                  <p role="status" aria-label="Turbo Mode managed state" className="text-xs text-amber-700">
                    Couldn't read whether Turbo Mode is managed.{' '}
                    <button type="button" onClick={locks.retry} className="font-medium underline">Retry</button>
                  </p>
                )}
                <span role="status" className="sr-only">
                  {turboAnnouncement}
                </span>
                <span id="turbo-mode-description" className="sr-only">
                  Turbo Mode runs every tool call without approval.
                </span>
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
                  onClick={() => void handleToggleTurboAudit()}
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
          <section aria-label="Turbo Log" className="max-h-56 overflow-y-auto border-b border-slate-200 bg-slate-50 px-6 py-3">
            <div className="mb-2 flex items-center justify-between">
              <h2 className="text-sm font-semibold text-slate-800">Turbo Log</h2>
              <div className="flex items-center gap-2">
                <button
                  type="button"
                  onClick={() => activeRoom && void loadTurboAudit(activeRoom.id)}
                  className="rounded px-2 py-1 text-xs text-slate-600 hover:bg-slate-200 focus-visible:outline-2 focus-visible:outline-indigo-600"
                >
                  Refresh
                </button>
                <button
                  type="button"
                  onClick={() => setIsTurboAuditOpen(false)}
                  className="rounded px-2 py-1 text-xs text-slate-600 hover:bg-slate-200 focus-visible:outline-2 focus-visible:outline-indigo-600"
                >
                  Close
                </button>
              </div>
            </div>
            {turboAuditError && <p role="alert" className="text-xs text-rose-700">{turboAuditError}</p>}
            {!turboAuditError && turboAuditEntries.length === 0 && (
              <p className="text-xs text-slate-500">
                Nothing to report: Turbo Mode does not gate tool calls, so only on/off changes are recorded.
              </p>
            )}
            <ol className="space-y-2">
              {turboAuditEntries.map((entry) => (
                <li key={entry.id} className="rounded-md border border-slate-200 bg-white px-3 py-2 text-xs">
                  <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
                    <time dateTime={entry.createdAt} className="text-slate-500">{new Date(entry.createdAt).toLocaleString()}</time>
                    <strong className={entry.outcome === 'escalate' ? 'text-amber-800' : 'text-emerald-700'}>
                      {entry.outcome}
                    </strong>
                    <span className="font-medium text-slate-800">{entry.target}</span>
                    {entry.botName && <span className="text-slate-500">by {entry.botName}</span>}
                  </div>
                  <p className="mt-1 whitespace-pre-wrap break-words text-slate-600">{entry.detail}</p>
                </li>
              ))}
            </ol>
          </section>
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
          {roomActionNotice && (
            <div role="status" className="rounded-lg border border-emerald-200 bg-emerald-50 px-4 py-2 text-xs text-emerald-800">
              {roomActionNotice}
            </div>
          )}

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

          {activeRoom?.turboModeEnabled && !turboBannerHidden && (
            // #923: the room flag is the *requested* state; TurboModePolicy clamps it with the managed allowlist, so a
            // stored yes under `TurboMode:Allowed=false` runs nothing unsupervised. The strip stays visible so the stale
            // flag is not hidden, and its wording follows the confirmed lock - an unknown (pending/failed) answer is
            // not reported as managed, per the no-claims-from-an-absent-answer rule in #830.
            <TurboBanner managed={turboIsLocked} onTurnOff={() => void handleToggleTurboMode()} onHide={hideTurboBanner} />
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
