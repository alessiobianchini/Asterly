import { useEffect, useMemo, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import { Link } from 'react-router-dom'
import { Paperclip, Send, Settings, Square, Wrench } from 'lucide-react'
import {
  createRoom,
  deleteRoom,
  fetchBots,
  fetchRooms,
  updateRoom,
  updateRoomBots,
} from '../api/client'
import { ApprovalCard } from '../components/ApprovalCard'
import { BotAvatar } from '../components/BotAvatar'
import { RoomSidebar } from '../components/RoomSidebar'
import { useRoomChat } from '../hooks/useRoomChat'
import type { BotResponse, RoomResponse } from '../types/api'

export function ChatPage() {
  const [rooms, setRooms] = useState<RoomResponse[]>([])
  const [allBots, setAllBots] = useState<BotResponse[]>([])
  const [activeRoomId, setActiveRoomId] = useState<string | null>(null)
  const [inputValue, setInputValue] = useState('')
  const [mentionQuery, setMentionQuery] = useState<string | null>(null)
  const [highlightedMentionIndex, setHighlightedMentionIndex] = useState(0)
  const [pageError, setPageError] = useState<string | null>(null)
  const inputRef = useRef<HTMLTextAreaElement | null>(null)
  const messagesEndRef = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    let cancelled = false
    Promise.all([fetchRooms(), fetchBots()])
      .then(([loadedRooms, loadedBots]) => {
        if (cancelled) return
        setRooms(loadedRooms)
        setAllBots(loadedBots)
        if (loadedRooms.length > 0) {
          setActiveRoomId((prev) => prev ?? loadedRooms[0].id)
        }
      })
      .catch((err: unknown) => {
        if (cancelled) return
        setPageError(err instanceof Error ? err.message : 'Failed to load workspace.')
      })

    return () => {
      cancelled = true
    }
  }, [])

  const activeRoom = useMemo(
    () => rooms.find((r) => r.id === activeRoomId) ?? null,
    [rooms, activeRoomId],
  )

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
    approvals,
    isLoading,
    isStreaming,
    orchestratorStatus,
    error: chatError,
    sendMessage,
    stopRun,
    resolveApprovalItem,
  } = useRoomChat(activeRoomId)

  useEffect(() => {
    messagesEndRef.current?.scrollIntoView?.({ behavior: 'smooth' })
  }, [messages.length, approvals.length])

  const mentionCandidates = useMemo(() => {
    if (mentionQuery === null || !activeRoom) return []
    const q = mentionQuery.toLowerCase()
    return activeRoom.bots.filter(
      (b) => b.isEnabled && b.name.toLowerCase().includes(q),
    )
  }, [mentionQuery, activeRoom])

  function updateMentionState(value: string) {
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
    updateMentionState(value)
  }

  function insertMention(botName: string) {
    const replaced = inputValue.replace(/(?:^|\s)@([a-zA-Z0-9_-]*)$/, (full) => {
      const leadingSpace = full.startsWith(' ') ? ' ' : ''
      return `${leadingSpace}@${botName} `
    })
    setInputValue(replaced)
    setMentionQuery(null)
    inputRef.current?.focus()
  }

  async function handleSubmit(e?: FormEvent) {
    e?.preventDefault()
    if (!inputValue.trim() || isStreaming || !activeRoomId) return
    const text = inputValue
    setInputValue('')
    setMentionQuery(null)
    await sendMessage(text)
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
      void handleSubmit()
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

  async function handleCreateRoom(name: string) {
    await runRoomAction(async () => {
      const created = await createRoom({
        name,
        botIds: allBots.filter((b) => b.isEnabled).map((b) => b.id),
      })
      setRooms((prev) => [...prev, created])
      setActiveRoomId(created.id)
    }, 'Failed to create room.')
  }

  async function handleRenameRoom(roomId: string, name: string, maxConsecutiveTurns?: number) {
    await runRoomAction(async () => {
      const updated = await updateRoom(roomId, { name, maxConsecutiveTurns })
      setRooms((prev) => prev.map((r) => (r.id === roomId ? updated : r)))
    }, 'Failed to rename room.')
  }

  async function handleDeleteRoom(roomId: string) {
    if (!window.confirm('Delete this chat room and its message history?')) {
      return
    }
    await runRoomAction(async () => {
      await deleteRoom(roomId)
      setRooms((prev) => {
        const remaining = prev.filter((r) => r.id !== roomId)
        if (activeRoomId === roomId) {
          setActiveRoomId(remaining[0]?.id ?? null)
        }
        return remaining
      })
    }, 'Failed to delete room.')
  }

  async function handleToggleRoomBot(roomId: string, botId: string) {
    const room = rooms.find((r) => r.id === roomId)
    if (!room) return
    await runRoomAction(async () => {
      const currentIds = room.bots.map((b) => b.id)
      const nextIds = currentIds.includes(botId)
        ? currentIds.filter((id) => id !== botId)
        : [...currentIds, botId]
      const updated = await updateRoomBots(roomId, nextIds)
      setRooms((prev) => prev.map((r) => (r.id === roomId ? updated : r)))
    }, 'Failed to update room bots.')
  }

  const timeline = useMemo(() => {
    const items = [
      ...messages.map((msg, idx) => ({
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
        order: messages.length + idx,
        approval,
      })),
    ]
    items.sort((a, b) => (a.timestamp !== b.timestamp ? a.timestamp - b.timestamp : a.order - b.order))
    return items
  }, [messages, approvals])

  const combinedError = pageError ?? chatError

  return (
    <div className="flex h-screen bg-white text-slate-900">
      <RoomSidebar
        rooms={rooms}
        activeRoomId={activeRoomId}
        allBots={allBots}
        onSelectRoom={setActiveRoomId}
        onCreateRoom={handleCreateRoom}
        onRenameRoom={handleRenameRoom}
        onDeleteRoom={handleDeleteRoom}
        onToggleRoomBot={handleToggleRoomBot}
      />

      <div className="flex min-w-0 flex-1 flex-col">
        <header className="flex items-center justify-between border-b border-slate-200 px-6 py-3">
          <div className="flex items-center gap-3">
            <h1 className="text-base font-semibold text-slate-900">
              {activeRoom ? activeRoom.name : 'MAFBot'}
            </h1>
            {activeRoom && (
              <div className="flex items-center -space-x-1.5">
                {activeRoom.bots.map((bot) => (
                  <BotAvatar
                    key={bot.id}
                    name={bot.name}
                    avatarIcon={bot.avatarIcon}
                    avatarColor={bot.avatarColor}
                    size="sm"
                  />
                ))}
              </div>
            )}
            {orchestratorStatus && (
              <span className="rounded-full bg-indigo-50 px-2.5 py-0.5 text-xs font-medium text-indigo-700">
                {orchestratorStatus}
              </span>
            )}
          </div>

          <Link
            to="/settings"
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50"
          >
            <Settings className="h-3.5 w-3.5" />
            Settings
          </Link>
        </header>

        <main className="flex-1 space-y-4 overflow-y-auto px-6 py-4">
          {combinedError && (
            <div className="rounded-lg border border-rose-200 bg-rose-50 px-4 py-2 text-xs text-rose-700">
              {combinedError}
            </div>
          )}

          {isLoading && (
            <p className="text-sm text-slate-500">Loading room history...</p>
          )}

          {!isLoading && messages.length === 0 && approvals.length === 0 && (
            <div className="flex h-full items-center justify-center text-sm text-slate-400">
              Start a conversation or @mention a bot to begin.
            </div>
          )}

          {timeline.map((item) => {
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

            const { msg } = item
            const isUser = msg.role === 'user'
            const meta = msg.botDefinitionId ? botLookup.get(msg.botDefinitionId) : undefined
            const avatarIcon = msg.avatarIcon ?? meta?.avatarIcon
            const avatarColor = msg.avatarColor ?? meta?.avatarColor

            return (
              <div
                key={item.key}
                className={`flex gap-3 ${isUser ? 'justify-end' : 'justify-start'}`}
              >
                {!isUser && (
                  <BotAvatar
                    name={msg.senderName}
                    avatarIcon={avatarIcon}
                    avatarColor={avatarColor}
                    size="md"
                  />
                )}
                <div
                  className={`max-w-2xl rounded-2xl px-4 py-2.5 text-sm shadow-xs ${
                    isUser
                      ? 'bg-indigo-600 text-white'
                      : 'border border-slate-200 bg-slate-50 text-slate-900'
                  }`}
                >
                  {!isUser && (
                    <div className="mb-1 text-xs font-semibold text-slate-700">
                      {msg.senderName}
                    </div>
                  )}
                  {msg.toolCalls && msg.toolCalls.length > 0 && (
                    <div className="mb-2 flex flex-wrap gap-1.5">
                      {msg.toolCalls.map((tc) => (
                        <span
                          key={tc.id}
                          className={`inline-flex items-center gap-1 rounded-full px-2 py-0.5 text-[11px] font-medium ${
                            tc.status === 'running'
                              ? 'bg-indigo-100 text-indigo-700'
                              : 'bg-slate-200 text-slate-700'
                          }`}
                        >
                          <Wrench className="h-3 w-3" />
                          {tc.status === 'running' ? `Using ${tc.name}...` : `Used ${tc.name}`}
                        </span>
                      ))}
                    </div>
                  )}
                  <div className="whitespace-pre-wrap leading-relaxed">
                    {msg.content || (msg.isStreaming ? '...' : '')}
                  </div>
                </div>
              </div>
            )
          })}

          <div ref={messagesEndRef} />
        </main>

        <footer className="relative border-t border-slate-200 bg-white px-6 py-3">
          {mentionQuery !== null && mentionCandidates.length > 0 && (
            <div
              role="listbox"
              aria-label="Bot mentions"
              className="absolute bottom-full left-6 mb-2 w-64 overflow-hidden rounded-xl border border-slate-200 bg-white shadow-lg"
            >
              {mentionCandidates.map((bot, idx) => (
                <button
                  key={bot.id}
                  type="button"
                  role="option"
                  aria-selected={idx === highlightedMentionIndex}
                  onClick={() => insertMention(bot.name)}
                  className={`flex w-full items-center gap-2.5 px-3 py-2 text-left text-xs ${
                    idx === highlightedMentionIndex
                      ? 'bg-indigo-50 text-indigo-700'
                      : 'text-slate-700 hover:bg-slate-50'
                  }`}
                >
                  <BotAvatar
                    name={bot.name}
                    avatarIcon={bot.avatarIcon}
                    avatarColor={bot.avatarColor}
                    size="sm"
                  />
                  <div className="min-w-0">
                    <div className="font-semibold">@{bot.name}</div>
                    <div className="truncate text-[11px] text-slate-500">
                      {bot.roleDescription}
                    </div>
                  </div>
                </button>
              ))}
            </div>
          )}

          <form onSubmit={handleSubmit} className="flex items-end gap-2">
            <label
              title="Attach text or code file"
              className={`inline-flex h-10 cursor-pointer items-center justify-center rounded-xl border border-slate-300 px-3 text-slate-600 hover:bg-slate-50 ${
                !activeRoom || isStreaming ? 'pointer-events-none opacity-50' : ''
              }`}
            >
              <Paperclip className="h-4 w-4" />
              <input
                type="file"
                className="hidden"
                accept=".txt,.md,.json,.ts,.tsx,.cs,.py,.log,.yaml,.yml,.xml"
                disabled={!activeRoom || isStreaming}
                onChange={async (e) => {
                  const file = e.target.files?.[0]
                  if (!file) return
                  const text = await file.text()
                  const clipped = text.length > 8000 ? `${text.slice(0, 8000)}\n...[truncated]` : text
                  setInputValue((prev) =>
                    `${prev ? `${prev}\n\n` : ''}[Attached: ${file.name}]\n\`\`\`\n${clipped}\n\`\`\``,
                  )
                  e.target.value = ''
                }}
              />
            </label>
            <textarea
              ref={inputRef}
              rows={1}
              value={inputValue}
              onChange={(e) => handleInputChange(e.target.value)}
              onKeyDown={handleKeyDown}
              placeholder={
                activeRoom
                  ? `Message ${activeRoom.name} (use @bot to mention)...`
                  : 'Select a room...'
              }
              disabled={!activeRoom || isStreaming}
              className="max-h-32 min-h-[40px] flex-1 resize-none rounded-xl border border-slate-300 px-3.5 py-2 text-sm text-slate-900 placeholder:text-slate-400 focus:border-indigo-500 focus:outline-none disabled:bg-slate-50"
            />

            {isStreaming ? (
              <button
                type="button"
                onClick={stopRun}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl bg-rose-600 px-4 text-sm font-medium text-white hover:bg-rose-700"
              >
                <Square className="h-3.5 w-3.5 fill-current" />
                Stop
              </button>
            ) : (
              <button
                type="submit"
                disabled={!activeRoom || !inputValue.trim()}
                className="inline-flex h-10 items-center gap-1.5 rounded-xl bg-indigo-600 px-4 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-50"
              >
                <Send className="h-3.5 w-3.5" />
                Send
              </button>
            )}
          </form>
        </footer>
      </div>
    </div>
  )
}
