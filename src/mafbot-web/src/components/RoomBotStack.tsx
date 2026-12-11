import { BotAvatar } from './BotAvatar'
import type { AgentActivity } from '../hooks/useRoomChat'
import type { RoomBotSummary } from '../types/api'

/** Overlapping avatars of the room's bots in the chat header; a bot that is working pulses. */
export function RoomBotStack({ bots, agentActivities }: { bots: RoomBotSummary[]; agentActivities: AgentActivity[] }) {
  return (
      <div className="flex items-center -space-x-1.5">
        {bots.slice(0, 6).map((bot) => {
          const activity = agentActivities.find((a) => a.botId === bot.id)
          const isWorking =
            activity &&
            (activity.state === 'thinking' ||
              activity.state === 'responding' ||
              activity.state === 'tool_running')
          return (
            <div
              key={bot.id}
              title={
                activity
                  ? `${bot.name}: ${
                      activity.state === 'tool_running'
                        ? `Running ${activity.currentToolName}`
                        : activity.state
                    }`
                  : bot.name
              }
              className={
                isWorking
                  ? 'relative z-10 rounded-full ring-2 ring-indigo-500 ring-offset-1 animate-pulse'
                  : ''
              }
            >
              <BotAvatar
                name={bot.name}
                avatarIcon={bot.avatarIcon}
                avatarColor={bot.avatarColor}
                size="sm"
              />
            </div>
          )
        })}
        {bots.length > 6 && (
          <span
            className="relative z-0 ml-2 rounded-full bg-slate-100 px-1.5 py-0.5 text-xs font-medium text-slate-600"
            title={bots.slice(6).map((b) => b.name).join(', ')}
          >
            +{bots.length - 6}
          </span>
        )}
      </div>
  )
}
