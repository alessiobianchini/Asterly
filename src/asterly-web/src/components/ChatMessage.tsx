import { useEffect, useRef, useState } from 'react'
import { Check, Copy, Loader2, Pencil, RotateCcw, Trash2, Wrench, X } from 'lucide-react'
import { BotAvatar } from './BotAvatar'
import { MAX_MESSAGE_LENGTH } from '../chatLimits'
import { CollapsibleMessage } from './CollapsibleMessage'
import { MarkdownContent } from './MarkdownContent'
import type { ChatMessageResponse as ChatMessageModel, ChatMessageToolCall } from '../types/api'

type BotMeta = { avatarIcon?: string; avatarColor?: string }

interface ChatMessageProps {
  msg: ChatMessageModel
  /** Avatar fallback from the bot definition, used when the stored message carries none. */
  meta?: BotMeta
  /** Last user message of the room, for the Retry button of a stored run failure. */
  lastUserMessage?: ChatMessageModel
  isLastUserMessage: boolean
  isStreaming: boolean
  copied: boolean
  onCopy: (id: string, content: string) => Promise<void> | void
  onSend: (content: string) => Promise<unknown> | void
  onResend: (id: string) => Promise<void> | void
  /** Replaces the text of a still-queued message; resolves with null, or the reason it was refused (issue 553). */
  onEditQueued?: (id: string, content: string, expectedContent: string) => Promise<string | null>
  /** Drops a still-queued message before the run reads it. */
  onDeleteQueued?: (id: string) => Promise<string | null>
}

/** The text the server refuses to store for a queued message: empty after trimming, or longer than the composer allows. */
function queuedTextProblem(text: string): string | null {
  if (text.trim().length === 0) return 'Write something before saving.'
  if (text.length > MAX_MESSAGE_LENGTH) {
    const over = text.length - MAX_MESSAGE_LENGTH
    return `${over.toLocaleString('en-US')} ${over === 1 ? 'character' : 'characters'} over the limit of ${MAX_MESSAGE_LENGTH.toLocaleString('en-US')}.`
  }
  return null
}

/** How much of a queued message's text names its Edit/Delete button, matching the held-message list. */
const QUEUED_NAME_EXCERPT = 40

const CONFLICT_COPY: Record<string, string> = {
  'already-read': 'The bots already read it.',
  changed: 'It changed since you loaded it.',
  'not-queued': 'It is not queued anymore.',
  failed: 'The change did not go through.',
}

/** The text the server stores for a turn that ran tools and wrote no answer. */
const TOOLS_ONLY_PLACEHOLDER = '(tools executed, no text response)'

/** Leaked tool-call markup some models write into the answer text. */
const LEAKED_TOOL_MARKUP = /<\/?(?:tool_call|tool_calls|tool_response)>/gi

/** From this many calls on, finished ones fold behind a one-line summary; running and failed ones stay visible. */
const FOLD_FROM = 4

function summarizeCalls(calls: ChatMessageToolCall[]): string {
  const counts = new Map<string, number>()
  for (const call of calls) counts.set(call.name, (counts.get(call.name) ?? 0) + 1)
  const parts = [...counts].sort((a, b) => b[1] - a[1]).map(([name, count]) => `${count} ${name}`)
  return `${calls.length} steps: ${parts.join(', ')}`
}

/** One call's pill. The error text is already in the visible label, so there is no title tooltip repeating it. */
function ToolPill({ call }: { call: ChatMessageToolCall }) {
  return (
    <span
      className={`inline-flex items-center gap-1 rounded-full px-2 py-0.5 text-caption font-medium ${
        call.status === 'running'
          ? 'bg-indigo-100 text-indigo-700'
          : call.status === 'failed'
            ? 'bg-rose-100 text-rose-700'
            : call.status === 'refused'
              ? 'bg-amber-100 text-amber-800'
            : 'bg-slate-200 text-slate-700'
      }`}
      role={call.status === 'refused' ? 'status' : undefined}
      aria-label={call.status === 'refused' ? `Refused: ${call.name}${call.error ? ` (${call.error})` : ''}` : undefined}
    >
      <Wrench className="h-3 w-3" aria-hidden="true" />
      {call.status === 'running'
        ? `Using ${call.name}...`
        : call.status === 'failed'
          ? `Failed: ${call.name}${call.error ? ` (${call.error})` : ''}`
          : call.status === 'refused'
            ? `Refused: ${call.name}${call.error ? ` (${call.error})` : ''}`
          : `Used ${call.name}`}
    </span>
  )
}

function formatDuration(ms: number): string {
  return ms < 1000 ? `${ms} ms` : `${(ms / 1000).toFixed(1)} s`
}

/** One transcript entry: a stored run failure, a user message, or a bot message (tool pills, reasoning, answer). */
export function ChatMessage({ msg, meta, lastUserMessage, isLastUserMessage, isStreaming, copied, onCopy, onSend, onResend, onEditQueued, onDeleteQueued }: ChatMessageProps) {
  // Issue 553: a queued message can still be rewritten or dropped, so the bubble holds its own editor state.
  const [isEditingQueued, setIsEditingQueued] = useState(false)
  const [draft, setDraft] = useState(msg.content)
  const [draftProblem, setDraftProblem] = useState<string | null>(null)
  const [isQueuedBusy, setIsQueuedBusy] = useState(false)
  const [queuedConflict, setQueuedConflict] = useState<{ reason: string; text: string } | null>(null)
  const [confirmingDelete, setConfirmingDelete] = useState(false)
  const editButtonRef = useRef<HTMLButtonElement>(null)
  const confirmTimer = useRef<number | null>(null)
  // The row and text the editor state below was taken for. Comparing it during render replaces the effect that
  // used to reset on [msg.id, msg.content], so a stale draft is never committed and painted before being dropped.
  const [editorAnchor, setEditorAnchor] = useState({ id: msg.id, content: msg.content })

  // The stored text is the truth: an edit elsewhere, or a different message in the same slot, closes the editor.
  if (editorAnchor.id !== msg.id || editorAnchor.content !== msg.content) {
    const sameMessage = editorAnchor.id === msg.id
    setEditorAnchor({ id: msg.id, content: msg.content })
    setDraft(msg.content)
    setDraftProblem(null)
    setIsEditingQueued(false)
    setConfirmingDelete(false)
    // The conflict notice belongs to the row, not to its text: its whole point is that the stored text could not be
    // changed, so an update arriving for the same message must not swallow the reason and the text held in it.
    if (!sameMessage) setQueuedConflict(null)
  }
  useEffect(() => () => { if (confirmTimer.current !== null) window.clearTimeout(confirmTimer.current) }, [])

  const queuedName = msg.content.slice(0, QUEUED_NAME_EXCERPT)
  // Closing the editor unmounts it and re-mounts the Edit button, so focus has to wait for that render.
  const focusEditAfterClose = useRef(false)
  useEffect(() => {
    if (!isEditingQueued && focusEditAfterClose.current) {
      focusEditAfterClose.current = false
      editButtonRef.current?.focus()
    }
  }, [isEditingQueued])
  function closeQueuedEditor() {
    setIsEditingQueued(false)
    setDraft(msg.content)
    setDraftProblem(null)
    focusEditAfterClose.current = true
  }

  const canChangeQueued = Boolean(msg.queued && !msg.undelivered && (onEditQueued || onDeleteQueued))

  function saveQueuedDraft() {
    const problem = queuedTextProblem(draft)
    if (problem) {
      setDraftProblem(problem)
      return
    }
    if (!onEditQueued) return
    // The editor closes while the save is in flight, so both controls stay reachable and the row can show its
    // busy state on them; the typed text survives in the conflict notice if the server refuses it.
    setIsEditingQueued(false)
    setDraftProblem(null)
    setQueuedConflict(null)
    setIsQueuedBusy(true)
    void onEditQueued(msg.id, draft.trim(), msg.content).then((reason) => {
      setIsQueuedBusy(false)
      if (reason) setQueuedConflict({ reason, text: draft.trim() })
      // Success updates msg.content, which resets the draft through the render-time comparison above.
    })
  }

  function deleteQueuedMessage() {
    if (!onDeleteQueued) return
    setConfirmingDelete(false)
    setIsQueuedBusy(true)
    void onDeleteQueued(msg.id).then((reason) => {
      setIsQueuedBusy(false)
      // The bubble stays on screen (the row may still be in the history), so the reason has to be said here.
      if (reason) setQueuedConflict({ reason, text: msg.content })
    })
  }

  function askDeleteConfirmation() {
    setConfirmingDelete(true)
    if (confirmTimer.current !== null) window.clearTimeout(confirmTimer.current)
    confirmTimer.current = window.setTimeout(() => setConfirmingDelete(false), 6000)
  }

  const queuedControls = (
    <div className="flex items-center gap-1" aria-busy={isQueuedBusy}>
      {onEditQueued && (isEditingQueued ? (
        <button
          type="button"
          onClick={closeQueuedEditor}
          className="rounded p-1 text-indigo-200 hover:bg-indigo-500 hover:text-white"
        >
          <X className="h-3 w-3" />
          <span className="sr-only">Close queued message editor</span>
        </button>
      ) : (
        <button
          type="button"
          ref={editButtonRef}
          title="Edit queued message"
          aria-label={`Edit queued message: ${queuedName}`}
          disabled={isQueuedBusy}
          onClick={() => { setDraft(msg.content); setDraftProblem(null); setQueuedConflict(null); setIsEditingQueued(true) }}
          className="rounded p-1 text-indigo-200 hover:bg-indigo-500 hover:text-white disabled:opacity-50"
        >
          <Pencil className="h-3 w-3" />
        </button>
      ))}
      {onDeleteQueued && (confirmingDelete ? (
        <button
          type="button"
          disabled={isQueuedBusy}
          onClick={deleteQueuedMessage}
          onKeyDown={(e) => { if (e.key === 'Escape') setConfirmingDelete(false) }}
          className="rounded border border-white/60 px-1.5 py-0.5 font-medium hover:bg-rose-500 disabled:opacity-50"
        >
          Confirm delete
        </button>
      ) : (
        <button
          type="button"
          title="Delete queued message"
          aria-label={`Delete queued message: ${queuedName}`}
          disabled={isQueuedBusy}
          onClick={askDeleteConfirmation}
          className="rounded p-1 text-indigo-200 hover:bg-indigo-500 hover:text-white disabled:opacity-50"
        >
          <Trash2 className="h-3 w-3" />
        </button>
      ))}
    </div>
  )

        if (msg.role === 'system') {
      // A stored run failure (issue 413): still visible after a reload, with a way to try again.
      return (
        <div
         
          role="group"
          aria-label="Run failed"
          className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-rose-200 bg-rose-50 px-4 py-2 text-xs text-rose-700"
        >
          <span>
            <span className="font-semibold">No reply: </span>
            {msg.content}
          </span>
          {lastUserMessage && (
            <button
              type="button"
              onClick={() => void onSend(lastUserMessage.content)}
              className="shrink-0 rounded border border-rose-300 px-2 py-0.5 font-semibold hover:bg-rose-100 focus-visible:outline-2 focus-visible:outline-rose-600"
            >
              Retry
            </button>
          )}
        </div>
      )
    }
    const automation = msg.role === 'user' ? /^\[(heartbeat|watchdog)\]\s*/i.exec(msg.content) : null
    if (automation) {
      // Messages the platform wrote itself (issue 207): one muted, collapsed row instead of a user bubble.
      return (
        <details className="rounded-lg border border-slate-200/80 bg-slate-50/80 px-3 py-1.5 text-xs text-slate-600">
          <summary className="cursor-pointer select-none font-medium text-slate-500">
            Automation: {automation[1].toLowerCase()}
          </summary>
          <p className="mt-1.5 whitespace-pre-wrap">{msg.content.slice(automation[0].length)}</p>
        </details>
      )
    }
    const isUser = msg.role === 'user'
    const answer = isUser ? msg.content : msg.content.replace(LEAKED_TOOL_MARKUP, '').trim()
    const workedOnly = !isUser && !msg.isStreaming && msg.content.trim() === TOOLS_ONLY_PLACEHOLDER
    const stepCount = msg.toolCalls?.length ?? 0
    const toolCalls = msg.toolCalls ?? []
    const fold = toolCalls.length >= FOLD_FROM
    const foldedCalls = fold ? toolCalls.filter((tc) => tc.status === 'done') : []
    const visibleCalls = fold ? toolCalls.filter((tc) => tc.status !== 'done') : toolCalls
        const avatarIcon = msg.avatarIcon ?? meta?.avatarIcon
    const avatarColor = msg.avatarColor ?? meta?.avatarColor

    return (
      <div
       
        className={`group/msg flex gap-3 ${isUser ? 'justify-end' : 'justify-start'}`}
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
          className={`min-w-0 max-w-2xl rounded-2xl px-4 py-2.5 text-sm shadow-xs ${
            isUser
              ? 'relative bg-indigo-600 text-white'
              : 'border border-slate-200 bg-slate-50 text-slate-900'
          }`}
        >
          <div className={isUser ? `absolute -top-3 right-2 rounded-lg bg-indigo-700 shadow-xs${canChangeQueued ? '' : ' opacity-0 transition-opacity group-hover/msg:opacity-100 group-focus-within/msg:opacity-100'}` : 'flex items-start justify-between gap-2'}>
            {!isUser ? (
              <div className="flex items-baseline gap-2 mb-1">
                <span className="text-xs font-semibold text-slate-700">{msg.senderName}</span>
                {msg.modelName && (
                  <span className="inline-flex items-center gap-1 rounded-full bg-indigo-100 px-1.5 py-0.5 text-micro font-medium text-indigo-700">
                    {msg.modelName}
                  </span>
                )}
                {msg.tokenCount != null && msg.tokenCount > 0 && (
                  <span className="inline-flex items-center gap-1 rounded-full bg-slate-100 px-1.5 py-0.5 text-micro font-medium text-slate-600">
                    <span className="h-1.5 w-1.5 rounded-full bg-slate-400" aria-hidden="true" />
                    {msg.tokenCount.toLocaleString()}
                  </span>
                )}
              </div>
            ) : null}
            <div className={`flex items-center gap-1 ${isUser ? '' : 'opacity-0 transition-opacity group-hover/msg:opacity-100 group-focus-within/msg:opacity-100'}`}>
              <button
                type="button"
                title="Copy message"
                aria-label="Copy message"
                onClick={() => void onCopy(msg.id, msg.content)}
                className={`relative rounded p-1 ${
                  isUser ? 'text-indigo-200 hover:bg-indigo-500 hover:text-white' : 'text-slate-400 hover:bg-slate-200 hover:text-slate-700'
                }`}
              >
                {copied ? <Check className="h-3 w-3" /> : <Copy className="h-3 w-3" />}
                <span className="sr-only" role="status">{copied ? 'Copied' : ''}</span>
              </button>
              {canChangeQueued && queuedControls}
              {isUser && !isStreaming && isLastUserMessage && (
                <button
                  type="button"
                  title="Re-run prompt"
                  aria-label="Re-run prompt"
                  onClick={() => void onSend(msg.content)}
                  className="rounded p-1 text-indigo-200 hover:bg-indigo-500 hover:text-white"
                >
                  <RotateCcw className="h-3 w-3" />
                </button>
              )}
            </div>
          </div>
          {msg.queued && !isEditingQueued && (
            <p role="status" className="mt-1 text-caption text-white">
              Queued: the bots read it at the start of their next turn.
            </p>
          )}
          {isEditingQueued && (
            <div className="mt-1.5">
              <textarea
                aria-label="Queued message text"
                aria-invalid={draftProblem ? 'true' : undefined}
                aria-describedby={draftProblem ? 'queued-message-hint' : undefined}
                value={draft}
                disabled={isQueuedBusy}
                rows={4}
                onChange={(e) => {
                  setDraft(e.target.value)
                  setDraftProblem(queuedTextProblem(e.target.value))
                }}
                onKeyDown={(e) => {
                  if (e.key === 'Escape') {
                    e.stopPropagation()
                    closeQueuedEditor()
                  } else if (e.key === 'Enter' && (e.metaKey || e.ctrlKey)) {
                    e.preventDefault()
                    saveQueuedDraft()
                  }
                }}
                className="w-full rounded-lg border border-white/40 bg-white/10 p-2 text-sm text-white placeholder:text-indigo-200 focus-visible:outline-2 focus-visible:outline-white"
              />
              <div className="mt-1 flex items-center gap-2">
                <button
                  type="button"
                  onClick={saveQueuedDraft}
                  disabled={isQueuedBusy}
                  className="rounded bg-white/90 px-2 py-0.5 font-semibold text-indigo-700 hover:bg-white disabled:opacity-50"
                >
                  Save
                </button>
                <button
                  type="button"
                  onClick={closeQueuedEditor}
                  disabled={isQueuedBusy}
                  className="rounded px-2 py-0.5 font-medium text-indigo-100 hover:bg-indigo-500 disabled:opacity-50"
                >
                  Cancel
                </button>
              </div>
              {draftProblem && (
                <p id="queued-message-hint" role="status" className="mt-1 text-caption text-amber-100">
                  {draftProblem}
                </p>
              )}
            </div>
          )}
          {queuedConflict && (
            <p role="status" aria-label="Queued message not changed" className="mt-1 flex flex-wrap items-center gap-2 text-caption text-amber-100">
              <span>
                {CONFLICT_COPY[queuedConflict.reason] ?? CONFLICT_COPY.failed}{' '}
                <span className="font-medium">“{queuedConflict.text}”</span>
              </span>
              <button
                type="button"
                onClick={() => {
                  const text = queuedConflict.text
                  setQueuedConflict(null)
                  void onSend(text)
                }}
                className="rounded border border-amber-200 px-1.5 py-0.5 font-medium hover:bg-indigo-500"
              >
                Send as new message
              </button>
            </p>
          )}
          {msg.undelivered && (
            <p role="status" className="mt-1 flex flex-wrap items-center gap-2 text-caption text-amber-100">
              <span>Not delivered: the run ended before the bots read it.</span>
              <button
                type="button"
                onClick={() => void onResend(msg.id)}
                className="rounded border border-amber-200 px-1.5 py-0.5 font-medium hover:bg-indigo-500"
              >
                Send again
              </button>
            </p>
          )}
          {toolCalls.length > 0 && (
            <div className="mb-2 space-y-1.5">
              {visibleCalls.length > 0 && (
                <div className="flex flex-wrap gap-1.5">
                  {visibleCalls.map((tc) => (
                    <ToolPill key={tc.id} call={tc} />
                  ))}
                </div>
              )}
              {foldedCalls.length > 0 && (
                <details className="text-xs text-slate-600">
                  <summary className="cursor-pointer select-none font-medium text-slate-500">
                    {summarizeCalls(toolCalls)}
                    {/* The sender is part of the content, not an aria-label: a summary named by attribute is read
                        inconsistently across browsers, and several bots in one reply fold the same counts. */}
                    <span className="sr-only">, show earlier steps by {msg.senderName}</span>
                  </summary>
                  <div className="mt-1.5 flex flex-wrap gap-1.5">
                    {foldedCalls.map((tc) => (
                      <ToolPill key={tc.id} call={tc} />
                    ))}
                  </div>
                </details>
              )}
            </div>
          )}
          {msg.toolCalls?.filter((tc) => tc.arguments).map((tc) => (
            <details key={tc.id} className="mb-2 rounded-lg border border-slate-200/80 bg-slate-50/80 px-3 py-1.5 text-xs text-slate-600">
              <summary className="cursor-pointer select-none font-medium text-slate-500">
                Details: {tc.name}
                {tc.durationMs != null ? ` (${formatDuration(tc.durationMs)})` : ''}
                <span className="sr-only"> by {msg.senderName}</span>
              </summary>
              <pre className="mt-1.5 overflow-x-auto whitespace-pre-wrap break-all font-mono text-xs text-slate-500">{tc.arguments}</pre>
              {tc.argumentsTruncated && <p className="mt-1 text-caption text-slate-500">Arguments truncated.</p>}
            </details>
          ))}
          {!isUser && msg.reasoning && (
            <details
              open={msg.isStreaming && !msg.content}
              className="mb-2 rounded-lg border border-slate-200/80 bg-slate-50/80 px-3 py-2 text-xs text-slate-600"
            >
              <summary className="cursor-pointer select-none font-medium text-slate-500">
                Thinking
                <span className="sr-only"> by {msg.senderName}</span>
              </summary>
              <div className="mt-1.5 whitespace-pre-wrap font-mono text-xs leading-relaxed text-slate-500">
                {msg.reasoning}
              </div>
            </details>
          )}
          {isUser ? (
            <CollapsibleMessage text={msg.content}>
              <div className="whitespace-pre-wrap leading-relaxed">{msg.content}</div>
            </CollapsibleMessage>
          ) : workedOnly ? (
            <p className="leading-relaxed text-slate-500">
              Worked on it
              {stepCount > 0 ? `: ${stepCount} ${stepCount === 1 ? 'step' : 'steps'}` : ''}
            </p>
          ) : answer ? (
            msg.isStreaming ? (
              <MarkdownContent content={answer} />
            ) : (
              <CollapsibleMessage text={answer}>
                <MarkdownContent content={answer} />
              </CollapsibleMessage>
            )
          ) : (
            <div className="inline-flex items-center gap-1.5 leading-relaxed text-slate-500">
              {msg.isStreaming ? (
                <>
                  <Loader2 className="h-3.5 w-3.5 animate-spin text-indigo-500" />
                  <span>
                    {msg.toolCalls?.some((tc) => tc.status === 'running')
                      ? `Running ${msg.toolCalls.find((tc) => tc.status === 'running')?.name}...`
                      : 'Thinking...'}
                  </span>
                </>
              ) : (
                ''
              )}
            </div>
          )}
        </div>
      </div>
    )
}
