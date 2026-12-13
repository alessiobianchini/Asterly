import { Check, Copy, Loader2, RotateCcw, Wrench } from 'lucide-react'
import { BotAvatar } from './BotAvatar'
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
            : 'bg-slate-200 text-slate-700'
      }`}
    >
      <Wrench className="h-3 w-3" aria-hidden="true" />
      {call.status === 'running'
        ? `Using ${call.name}...`
        : call.status === 'failed'
          ? `Failed: ${call.name}${call.error ? ` (${call.error})` : ''}`
          : `Used ${call.name}`}
    </span>
  )
}

function formatDuration(ms: number): string {
  return ms < 1000 ? `${ms} ms` : `${(ms / 1000).toFixed(1)} s`
}

/** One transcript entry: a stored run failure, a user message, or a bot message (tool pills, reasoning, answer). */
export function ChatMessage({ msg, meta, lastUserMessage, isLastUserMessage, isStreaming, copied, onCopy, onSend, onResend }: ChatMessageProps) {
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
          <div className={isUser ? 'absolute -top-3 right-2 rounded-lg bg-indigo-700 shadow-xs opacity-0 transition-opacity group-hover/msg:opacity-100 group-focus-within/msg:opacity-100' : 'flex items-start justify-between gap-2'}>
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
          {msg.queued && (
            <p role="status" className="mt-1 text-caption text-white">
              Queued: the bots read it at the start of their next turn.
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
