import { BotAvatar } from './BotAvatar'
import type { RoomBotSummary } from '../types/api'

/** The @-mention suggestions above the composer (listbox driven by the textarea's combobox). */
export function MentionList({
  candidates,
  highlightedIndex,
  onPick,
}: {
  candidates: RoomBotSummary[]
  highlightedIndex: number
  onPick: (botName: string) => void
}) {
  return (
    <div
      id="bot-mentions"
      role="listbox"
      aria-label="Bot mentions"
      className="absolute bottom-full left-6 mb-2 w-64 overflow-hidden rounded-xl border border-slate-200 bg-white shadow-lg"
    >
      {candidates.map((bot, idx) => (
        <button
          key={bot.id}
          id={`mention-${bot.id}`}
          type="button"
          role="option"
          tabIndex={-1}
          aria-selected={idx === highlightedIndex}
          onClick={() => onPick(bot.name)}
          className={`flex w-full items-center gap-2.5 px-3 py-2 text-left text-xs ${
            idx === highlightedIndex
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
            <div className="truncate text-caption text-slate-500">
              {bot.roleDescription}
            </div>
          </div>
        </button>
      ))}
    </div>
  )
}
