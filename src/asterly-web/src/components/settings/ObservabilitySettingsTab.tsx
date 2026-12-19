import { useCallback, useEffect, useState } from 'react'
import { RefreshCw } from 'lucide-react'
import { fetchObservabilityLogs, fetchObservabilityMetrics, fetchObservabilityTraces } from '../../api/client'
import type { LogsResponse, MetricRow, MetricsSnapshot, RequestTrace } from '../../types/api'
import { LatencyTrendPanel } from './LatencyTrendPanel'

const RANGES = [
  { label: 'Last 5 minutes', minutes: 5 },
  { label: 'Last 15 minutes', minutes: 15 },
  { label: 'Last hour', minutes: 60 },
  { label: 'Last 6 hours', minutes: 360 },
  { label: 'Last 24 hours', minutes: 1440 },
] as const

const REFRESH_OPTIONS = [
  { label: 'Off', seconds: 0 },
  { label: 'Every 5 s', seconds: 5 },
  { label: 'Every 15 s', seconds: 15 },
  { label: 'Every 30 s', seconds: 30 },
  { label: 'Every 60 s', seconds: 60 },
] as const

const LEVELS = ['Information', 'Warning', 'Error', 'Critical'] as const
const LINE_OPTIONS = [50, 100, 200, 500] as const

const LEVEL_CLASS: Record<string, string> = {
  Critical: 'text-red-700',
  Error: 'text-red-600',
  Warning: 'text-amber-700',
  Information: 'text-slate-600',
}

const CARDS: { metric: string; label: string }[] = [
  { metric: 'asterly.runs.started', label: 'Runs started' },
  { metric: 'asterly.runs.finished', label: 'Runs finished' },
  { metric: 'asterly.turns.completed', label: 'Bot turns' },
  { metric: 'asterly.errors', label: 'Failed runs' },
  { metric: 'asterly.llm.tokens', label: 'LLM tokens' },
  { metric: 'asterly.tool.calls', label: 'Tool calls' },
  { metric: 'asterly.approvals', label: 'Approvals' },
  { metric: 'asterly.llm.attempts', label: 'LLM attempts' },
  { metric: 'asterly.llm.retries', label: 'LLM retries' },
  { metric: 'asterly.llm.timeouts', label: 'LLM timeouts' },
]

function formatNumber(value: number): string {
  return new Intl.NumberFormat().format(Math.round(value))
}

function describeParts(row: MetricRow | undefined): string {
  if (!row || row.parts.length === 0) return ''
  return row.parts.map((p) => `${p.label.replace(/^[^=]+=/, '')}: ${formatNumber(p.value)}`).join(' · ')
}

function statusClass(status: number | null): string {
  if (status === null) return 'text-slate-600'
  if (status >= 500) return 'text-red-600'
  if (status >= 400) return 'text-amber-700'
  return 'text-emerald-700'
}

/** Local dashboard: metric totals since start, recent API requests and a filtered tail of the API log. */
export function ObservabilitySettingsTab() {
  const [rangeMinutes, setRangeMinutes] = useState<number>(15)
  const [refreshSeconds, setRefreshSeconds] = useState<number>(15)
  const [levels, setLevels] = useState<string[]>(['Warning', 'Error', 'Critical'])
  const [query, setQuery] = useState('')
  const [lineLimit, setLineLimit] = useState<number>(100)
  const [metrics, setMetrics] = useState<MetricsSnapshot | null>(null)
  const [traces, setTraces] = useState<RequestTrace[]>([])
  const [logs, setLogs] = useState<LogsResponse | null>(null)
  const [error, setError] = useState<string | null>(null)
  /** True from mount until the first response lands, and again on every reload, so a refetch is announced too. */
  const [isLoading, setIsLoading] = useState(true)
  const [updatedAt, setUpdatedAt] = useState<Date | null>(null)
  // Bumped on every reload so child panels (latency trend) follow the same timer without a second one.
  const [refreshToken, setRefreshToken] = useState(0)

  const load = useCallback(async () => {
    setIsLoading(true)
    const since = new Date(Date.now() - rangeMinutes * 60_000).toISOString()
    try {
      const [loadedMetrics, loadedTraces, loadedLogs] = await Promise.all([
        fetchObservabilityMetrics(),
        fetchObservabilityTraces(since),
        fetchObservabilityLogs({ levels, query, since, limit: lineLimit }),
      ])
      setMetrics(loadedMetrics)
      setTraces(loadedTraces)
      setLogs(loadedLogs)
      setError(null)
      setUpdatedAt(new Date())
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load observability data.')
    } finally {
      setIsLoading(false)
      setRefreshToken((token) => token + 1)
    }
  }, [rangeMinutes, levels, query, lineLimit])

  useEffect(() => {
    const timer = setTimeout(() => void load(), query ? 300 : 0)
    return () => clearTimeout(timer)
  }, [load, query])

  useEffect(() => {
    if (refreshSeconds <= 0) return
    const timer = setInterval(() => void load(), refreshSeconds * 1000)
    return () => clearInterval(timer)
  }, [load, refreshSeconds])

  function toggleLevel(level: string) {
    setLevels((current) => (current.includes(level) ? current.filter((l) => l !== level) : [...current, level]))
  }

  const rows = new Map((metrics?.metrics ?? []).map((m) => [m.name, m]))

  return (
    <section aria-labelledby="settings-observability-heading" aria-busy={isLoading} className="space-y-6">
      <div>
        <h2 id="settings-observability-heading" className="text-lg font-semibold text-slate-900">Observability</h2>
        <p className="text-sm text-slate-500">
          Metrics, recent API requests and warnings from this installation. Nothing leaves this machine.
        </p>
      </div>

      <div className="flex flex-wrap items-end gap-4 rounded-xl border border-slate-200 bg-white p-4">
        <label className="text-sm font-medium text-slate-700">
          Time range
          <select
            value={rangeMinutes}
            onChange={(e) => setRangeMinutes(Number(e.target.value))}
            className="mt-1 block rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-700"
          >
            {RANGES.map((r) => <option key={r.minutes} value={r.minutes}>{r.label}</option>)}
          </select>
        </label>
        <label className="text-sm font-medium text-slate-700">
          Auto-refresh
          <select
            value={refreshSeconds}
            onChange={(e) => setRefreshSeconds(Number(e.target.value))}
            className="mt-1 block rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-700"
          >
            {REFRESH_OPTIONS.map((r) => <option key={r.seconds} value={r.seconds}>{r.label}</option>)}
          </select>
        </label>
        <button
          type="button"
          onClick={() => void load()}
          disabled={isLoading}
          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
        >
          <RefreshCw aria-hidden="true" className={`h-4 w-4 ${isLoading ? 'animate-spin' : ''}`} />
          Refresh
        </button>
        {updatedAt && <span className="text-xs text-slate-500">Updated {updatedAt.toLocaleTimeString()}</span>}
      </div>

      {error && (
        <p role="alert" className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">{error}</p>
      )}

      {/* Polite status: the rows below keep the previous window while a reload is in flight or after it failed. */}
      <p role="status" aria-label="Observability status" className="text-sm text-slate-600">
        {isLoading
          ? 'Loading observability data…'
          : error
            ? (updatedAt === null
                ? 'No data loaded yet.'
                : `Showing data from ${updatedAt.toLocaleTimeString()}; it is out of date.`)
            : 'Observability data loaded.'}
      </p>

      <section aria-labelledby="obs-metrics-heading" aria-busy={isLoading} className="space-y-2">
        <h3 id="obs-metrics-heading" className="text-sm font-semibold text-slate-900">Metrics</h3>
        <p className="text-xs text-slate-500">
          {metrics ? `Totals since the app started (${new Date(metrics.startedAt).toLocaleString()}); the time range does not apply.` : 'Loading…'}
        </p>
        <ul className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {CARDS.map(({ metric, label }) => {
            const row = rows.get(metric)
            return (
              <li key={metric} className="rounded-xl border border-slate-200 bg-white p-3">
                <p className="text-xs font-medium text-slate-500">{label}</p>
                <p className="text-xl font-semibold text-slate-900">{formatNumber(row?.total ?? 0)}</p>
                {describeParts(row) && <p className="mt-0.5 text-xs text-slate-500">{describeParts(row)}</p>}
              </li>
            )
          })}
        </ul>
      </section>

      <LatencyTrendPanel rangeMinutes={rangeMinutes} refreshToken={refreshToken} />

      <section aria-labelledby="obs-traces-heading" aria-busy={isLoading} className="space-y-2">
        <h3 id="obs-traces-heading" className="text-sm font-semibold text-slate-900">Recent API requests</h3>
        {updatedAt === null ? (
          <p className="text-sm text-slate-500">Loading…</p>
        ) : traces.length === 0 ? (
          <p className="rounded-xl border border-dashed border-slate-300 bg-white p-4 text-sm text-slate-500">
            No API requests in the selected range.
          </p>
        ) : (
          <div
            role="region"
            aria-label="Recent API requests table"
            tabIndex={0}
            className="overflow-x-auto rounded-xl border border-slate-200 bg-white"
          >
            <table className="w-full text-left text-sm text-slate-700">
              <thead>
                <tr className="border-b border-slate-200 text-xs uppercase text-slate-500">
                  <th scope="col" className="whitespace-nowrap px-3 py-2 font-medium">Time</th>
                  <th scope="col" className="whitespace-nowrap px-3 py-2 font-medium">Method</th>
                  <th scope="col" className="px-3 py-2 font-medium">Path</th>
                  <th scope="col" className="whitespace-nowrap px-3 py-2 font-medium">Status</th>
                  <th scope="col" className="whitespace-nowrap px-3 py-2 text-right font-medium">Duration</th>
                </tr>
              </thead>
              <tbody>
                {traces.map((t) => (
                  <tr key={t.traceId} className="border-b border-slate-100 last:border-0">
                    <td className="whitespace-nowrap px-3 py-1.5">{new Date(t.startedAt).toLocaleTimeString()}</td>
                    <td className="px-3 py-1.5 font-medium">{t.method}</td>
                    <td className="break-all px-3 py-1.5 font-mono text-xs">{t.path}</td>
                    <td className={`px-3 py-1.5 font-medium ${statusClass(t.statusCode)}`}>{t.statusCode ?? '—'}</td>
                    <td className="whitespace-nowrap px-3 py-1.5 text-right">{formatNumber(t.durationMs)} ms</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </section>

      <section aria-labelledby="obs-logs-heading" aria-busy={isLoading} className="space-y-3">
        <h3 id="obs-logs-heading" className="text-sm font-semibold text-slate-900">Log</h3>
        <div className="flex flex-wrap items-end gap-4">
          <fieldset className="flex flex-wrap items-center gap-3">
            <legend className="sr-only">Log levels</legend>
            {LEVELS.map((level) => (
              <label key={level} className="inline-flex items-center gap-1.5 text-sm text-slate-700">
                <input type="checkbox" checked={levels.includes(level)} onChange={() => toggleLevel(level)} />
                {level}
              </label>
            ))}
          </fieldset>
          <label className="text-sm font-medium text-slate-700">
            Search log
            <input
              type="search"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              placeholder="Text or category"
              className="mt-1 block rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-900"
            />
          </label>
          <label className="text-sm font-medium text-slate-700">
            Lines
            <select
              value={lineLimit}
              onChange={(e) => setLineLimit(Number(e.target.value))}
              className="mt-1 block rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-700"
            >
              {LINE_OPTIONS.map((n) => <option key={n} value={n}>{n}</option>)}
            </select>
          </label>
        </div>
        <p className="text-xs text-slate-500">
          The desktop app writes warnings and errors to the log file; the Information level only shows entries when the host logs them.
        </p>
        {logs && !logs.available ? (
          <p className="rounded-xl border border-dashed border-slate-300 bg-white p-4 text-sm text-slate-500">
            No log file was found for this installation.
          </p>
        ) : logs && logs.entries.length === 0 ? (
          <p className="rounded-xl border border-dashed border-slate-300 bg-white p-4 text-sm text-slate-500">
            No log entries match the filters.
          </p>
        ) : (
          <div
            role="log"
            aria-label="Log entries"
            aria-live="off"
            tabIndex={0}
            className="max-h-96 overflow-auto rounded-xl border border-slate-200 bg-white p-3 font-mono text-xs"
          >
            {logs?.entries.map((entry, index) => (
              <div key={`${entry.timestamp}-${index}`} className="whitespace-pre-wrap break-words py-0.5">
                <span className="text-slate-500">{new Date(entry.timestamp).toLocaleString()}</span>{' '}
                <span className={`font-semibold ${LEVEL_CLASS[entry.level] ?? 'text-slate-600'}`}>{entry.level}</span>{' '}
                <span className="text-slate-600">{entry.category}</span>{' '}
                <span className="text-slate-900">{entry.message}</span>
              </div>
            ))}
          </div>
        )}
      </section>
    </section>
  )
}
