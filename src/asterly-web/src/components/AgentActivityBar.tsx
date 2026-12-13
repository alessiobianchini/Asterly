import { Check, Loader2 } from 'lucide-react'
import { BotAvatar } from './BotAvatar'
import type { AgentActivity } from '../hooks/useRoomChat'

/**
 * Status strip under the transcript: what each bot is doing while a run streams. It is deliberately not a live
 * region - the reply/approval regions in ChatPage announce the run once; the per-bot text here is model-influenced.
 */
export function AgentActivityBar({ agentActivities, orchestratorStatus }: { agentActivities: AgentActivity[]; orchestratorStatus?: string | null }) {
  return (
  <div
    role="group"
    aria-live="off"
    aria-label="Active agents"
    className="mb-2.5 flex flex-wrap items-center gap-2 rounded-xl border border-indigo-100 bg-indigo-50/70 px-3 py-2 text-xs"
  >
    {agentActivities.length === 0 ? (
      <span className="inline-flex items-center gap-1.5 font-medium text-indigo-700">
        <Loader2 className="h-3.5 w-3.5 animate-spin" />
        {orchestratorStatus ?? 'Coordinator is selecting next agent...'}
      </span>
    ) : (
      agentActivities.map((activity) => {
        const isDone = activity.state === 'done'
        const label =
          activity.state === 'tool_running'
            ? `Running ${activity.currentToolName ?? 'tool'}...`
            : activity.state === 'responding'
              ? 'Writing response...'
              : activity.state === 'waiting_approval'
                ? 'Waiting for approval'
                : activity.state === 'done'
                  ? 'Done'
                  : 'Thinking...'
        return (
          <span
            key={activity.botId}
            className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-1 font-medium ${
              isDone
                ? 'border-slate-200 bg-white text-slate-500'
                : 'border-indigo-200 bg-white text-indigo-700 shadow-2xs'
            }`}
          >
            <BotAvatar
              name={activity.botName}
              avatarIcon={activity.avatarIcon}
              avatarColor={activity.avatarColor}
              size="sm"
            />
            <span className="font-semibold">{activity.botName}</span>
            <span className="text-slate-400">·</span>
            {isDone ? (
              <Check className="h-3 w-3 text-emerald-600" />
            ) : (
              <Loader2 className="h-3 w-3 animate-spin text-indigo-600" />
            )}
            <span>{label}</span>
          </span>
        )
      })
    )}
  </div>
  )
}
