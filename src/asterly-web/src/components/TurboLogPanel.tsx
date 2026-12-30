import type { AuditEntryResponse } from '../types/api'

/** The room's Turbo Mode audit entries, shown under the chat header. */
export function TurboLogPanel({
  entries,
  error,
  onRefresh,
  onClose,
}: {
  entries: AuditEntryResponse[]
  error: string | null
  onRefresh: () => void
  onClose: () => void
}) {
  return (
    <section aria-label="Turbo Log" className="max-h-56 overflow-y-auto border-b border-slate-200 bg-slate-50 px-6 py-3">
      <div className="mb-2 flex items-center justify-between">
        <h2 className="text-sm font-semibold text-slate-800">Turbo Log</h2>
        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={onRefresh}
            className="rounded px-2 py-1 text-xs text-slate-600 hover:bg-slate-200 focus-visible:outline-2 focus-visible:outline-indigo-600"
          >
            Refresh
          </button>
          <button
            type="button"
            onClick={onClose}
            className="rounded px-2 py-1 text-xs text-slate-600 hover:bg-slate-200 focus-visible:outline-2 focus-visible:outline-indigo-600"
          >
            Close
          </button>
        </div>
      </div>
      {error && <p role="alert" className="text-xs text-rose-700">{error}</p>}
      {!error && entries.length === 0 && (
        <p className="text-xs text-slate-500">
          Nothing to report: Turbo Mode does not gate tool calls, so only on/off changes are recorded.
        </p>
      )}
      <ol className="space-y-2">
        {entries.map((entry) => (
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
  )
}
