import { useCallback, useEffect, useState } from 'react'
import { fetchPluginUsage } from '../../api/client'
import type { PluginResponse, PluginUsageResponse, PluginUsageRow } from '../../types/api'

/** Name the backend gives entries written before #609, and tool calls from built-in tools. */
const UNKNOWN = 'unknown'

interface PluginUsageTableProps {
  /** Enabled plugins, so one that was never used is shown instead of silently missing. */
  plugins: PluginResponse[]
  /** yyyy-mm-dd (start of day, UTC); empty means "from the beginning". */
  from?: string
  /** yyyy-mm-dd (end of day, UTC). */
  to?: string
}

function formatUsageTime(iso: string | null): string {
  return iso === null ? '—' : new Date(iso).toLocaleString()
}

interface DisplayRow extends PluginUsageRow {
  /** Enabled in this room but with no matching audit entry at all. */
  neverUsed?: boolean
}

function UsageRows({ rows, caption, busy }: { rows: DisplayRow[]; caption: string; busy: boolean }) {
  return (
    <table aria-busy={busy} className="w-full text-left text-sm text-slate-700">
      <caption className="px-3 pt-2 text-left text-xs font-medium text-slate-500">{caption}</caption>
      <thead>
        <tr className="border-b border-slate-200 text-xs uppercase text-slate-500">
          <th scope="col" className="px-3 py-2 font-medium">Plugin</th>
          <th scope="col" className="px-3 py-2 text-right font-medium">Calls</th>
          <th scope="col" className="px-3 py-2 text-right font-medium">Failures</th>
          <th scope="col" className="px-3 py-2 font-medium">Last used</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((row) => (
          <tr key={`${caption}-${row.name}`} className="border-b border-slate-100 last:border-0">
            <th scope="row" className="px-3 py-1.5 font-medium text-slate-900">{row.name}</th>
            <td className="px-3 py-1.5 text-right tabular-nums">{row.calls}</td>
            <td className="px-3 py-1.5 text-right tabular-nums">{row.failures}</td>
            <td className="whitespace-nowrap px-3 py-1.5 text-slate-500">
              {row.neverUsed ? (
                'never used'
              ) : row.lastUsedAt ? (
                <time dateTime={row.lastUsedAt}>{formatUsageTime(row.lastUsedAt)}</time>
              ) : (
                '—'
              )}
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  )
}

/**
 * Tool usage grouped by plugin and by bot (issue 609). Counts come from the audit trail, so a plugin
 * that is enabled but has never been called has no row of its own and is flagged here instead.
 */
export function PluginUsageTable({ plugins, from, to }: PluginUsageTableProps) {
  const [usage, setUsage] = useState<PluginUsageResponse | null>(null)
  const [error, setError] = useState<string | null>(null)
  /** True while a request is in flight, so a refetch is announced too, not only the first load. */
  const [pending, setPending] = useState(true)

  const load = useCallback(async () => {
    setPending(true)
    try {
      setUsage(await fetchPluginUsage({ from, to }))
      setError(null)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load plugin usage.')
    } finally {
      setPending(false)
    }
  }, [from, to])

  useEffect(() => {
    const timer = setTimeout(() => void load(), 0)
    return () => clearTimeout(timer)
  }, [load])

  const pluginRows = usage?.byPlugin ?? []
  const usedNames = new Set(pluginRows.map((row) => row.name.toLowerCase()))
  // AC3: an enabled plugin with no audit entry is shown as a zero row, never omitted.
  const pluginDisplay: DisplayRow[] = [
    ...pluginRows,
    ...plugins
      .filter((p) => p.isEnabled && !usedNames.has(p.name.toLowerCase()))
      .map((p) => ({ name: p.name, calls: 0, failures: 0, lastUsedAt: null, neverUsed: true })),
  ]
  const isEmpty = usage !== null && pluginDisplay.length === 0 && usage.byBot.length === 0

  return (
    <section
      aria-labelledby="plugin-usage-heading"
      aria-busy={pending}
      className="space-y-3 overflow-x-auto rounded-xl border border-slate-200 bg-white p-6 shadow-sm"
    >
      <div>
        <h3 id="plugin-usage-heading" className="text-sm font-semibold text-slate-900">Plugin usage</h3>
        <p className="text-xs text-slate-500">
          Tool calls recorded in the audit trail, grouped by the plugin that provided the tool.
        </p>
      </div>

      {error && (
        <p role="alert" className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {error}
        </p>
      )}

      {!error && (
        <p role="status" className="text-sm text-slate-600">
          {pending ? 'Loading plugin usage…' : 'Plugin usage loaded.'}
        </p>
      )}

      {usage === null && !error && (
        <div aria-hidden="true" className="h-32 animate-pulse rounded-xl border border-slate-200 bg-slate-100" />
      )}

      {usage !== null && isEmpty && (
        <p className="rounded-xl border border-dashed border-slate-300 bg-white p-4 text-sm text-slate-500">
          No tool calls recorded yet.
        </p>
      )}

      {usage !== null && !isEmpty && (
        <div className="space-y-4">
          <UsageRows rows={pluginDisplay} caption="By plugin" busy={pending} />

          <UsageRows rows={usage.byBot} caption="By bot" busy={pending} />

          {pluginRows.some((row) => row.name.toLowerCase() === UNKNOWN) && (
            <p className="text-xs text-slate-400">
              “{UNKNOWN}” groups entries written before plugin attribution existed, and calls from built-in tools.
            </p>
          )}
        </div>
      )}
    </section>
  )
}
