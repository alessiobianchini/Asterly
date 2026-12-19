import { useCallback, useEffect, useState } from 'react'
import { fetchObservabilitySeries } from '../../api/client'
import type { LatencyPoint, LatencySeriesResponse } from '../../types/api'

/* Geometry lives in the viewBox; every painted color is a CSS custom property
   (see index.css) so the chart re-themes with the OS without a rebuild. */
const CHART = { width: 600, height: 170, top: 12, right: 14, bottom: 24, left: 48 }
const GRID_COLOR = 'var(--maf-chart-grid)'
const AXIS_COLOR = 'var(--maf-chart-axis)'
const P50_COLOR = 'var(--maf-chart-series-a)'
const P95_COLOR = 'var(--maf-chart-series-b)'

function formatMs(value: number): string {
  return value >= 1000 ? `${(value / 1000).toFixed(value >= 10000 ? 0 : 1)} s` : `${Math.round(value * 10) / 10} ms`
}

/** Rounds up to 1/2/5 × 10ⁿ so the y-axis gets readable grid lines. */
function niceCeil(value: number): number {
  if (value <= 0) return 1
  const exponent = Math.floor(Math.log10(value))
  const scaled = value / 10 ** exponent
  const step = scaled <= 1 ? 1 : scaled <= 2 ? 2 : scaled <= 5 ? 5 : 10
  return step * 10 ** exponent
}

function bucketLabel(bucketMs: number): string {
  return bucketMs >= 60_000 ? `${Math.round(bucketMs / 60_000)} min` : `${Math.round(bucketMs / 1000)} s`
}

/** Median of an unsorted list; null when empty. */
function median(values: number[]): number | null {
  if (values.length === 0) return null
  const sorted = [...values].sort((a, b) => a - b)
  const middle = Math.floor(sorted.length / 2)
  return sorted.length % 2 === 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2
}

function scale(points: LatencyPoint[]) {
  const innerWidth = CHART.width - CHART.left - CHART.right
  const innerHeight = CHART.height - CHART.top - CHART.bottom
  const max = niceCeil(Math.max(0, ...points.flatMap((p) => [p.p50 ?? 0, p.p95 ?? 0])))
  const x = (index: number) =>
    CHART.left + (points.length <= 1 ? innerWidth / 2 : (index / (points.length - 1)) * innerWidth)
  const y = (value: number) => CHART.top + innerHeight - (Math.min(value, max) / max) * innerHeight
  return { x, y, max, innerHeight }
}

/** Runs of consecutive non-empty buckets: gaps stay gaps instead of drawing a false straight line. */
function seriesRuns(points: LatencyPoint[], pick: (p: LatencyPoint) => number | null): number[][] {
  const runs: number[][] = []
  let current: number[] = []
  points.forEach((point, index) => {
    if (pick(point) === null) {
      if (current.length > 0) runs.push(current)
      current = []
      return
    }
    current.push(index)
  })
  if (current.length > 0) runs.push(current)
  return runs
}

function linePath(
  points: LatencyPoint[],
  pick: (p: LatencyPoint) => number | null,
  x: (i: number) => number,
  y: (v: number) => number,
): string {
  return seriesRuns(points, pick)
    .map((run) => run.map((index, i) => `${i === 0 ? 'M' : 'L'}${x(index).toFixed(1)} ${y(pick(points[index])!).toFixed(1)}`).join(' '))
    .join(' ')
}

/** Standalone buckets have no segment to join, so they get a dot instead of disappearing. */
function lonePoints(
  points: LatencyPoint[],
  pick: (p: LatencyPoint) => number | null,
  x: (i: number) => number,
  y: (v: number) => number,
) {
  return seriesRuns(points, pick)
    .filter((run) => run.length === 1)
    .map(([index]) => ({ cx: x(index), cy: y(pick(points[index])!), key: points[index].bucketStart }))
}

interface LatencyTrendPanelProps {
  /** Minutes back to plot; comes from the tab's single Time range selector. */
  rangeMinutes: number
  /** Incremented by the tab on every reload so the panel follows the same auto-refresh. */
  refreshToken: number
}

/** Latency trend (p50/p95) over the selected range, with a table fallback for keyboard and screen readers. */
export function LatencyTrendPanel({ rangeMinutes, refreshToken }: LatencyTrendPanelProps) {
  const [series, setSeries] = useState<LatencySeriesResponse | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [showTable, setShowTable] = useState(false)
  /** Key of the request whose response is on screen; `pending` is derived from it, so no effect sets state. */
  const [loadedKey, setLoadedKey] = useState<string | null>(null)

  // Identifies a window+refresh pair. refreshToken is folded in so a parent tick re-runs the subscription.
  const requestKey = `${rangeMinutes}:${refreshToken}`

  const load = useCallback(async (key: string) => {
    const since = new Date(Date.now() - rangeMinutes * 60_000).toISOString()
    try {
      const loaded = await fetchObservabilitySeries(since)
      setSeries(loaded)
      setError(null)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load the latency trend.')
    } finally {
      // Only a settled request clears pending; a response for a superseded key leaves it set.
      setLoadedKey(key)
    }
  }, [rangeMinutes])

  // refreshToken lets the parent tab drive this panel from its own auto-refresh timer.
  // The timeout keeps this effect a pure subscription: a newer refresh cancels an in-flight load.
  useEffect(() => {
    const timer = setTimeout(() => void load(requestKey), 0)
    return () => clearTimeout(timer)
  }, [load, requestKey])

  // A refetch of an already-drawn chart must still say so: the old buckets stay visible until it lands.
  const pending = loadedKey !== requestKey

  const points = series?.points ?? []
  const populated = points.filter((p) => p.count > 0)
  const { x, y, max } = scale(points)
  const p95Values = populated.map((p) => p.p95 ?? 0)
  const highest = p95Values.length > 0 ? Math.max(...p95Values) : null
  const lowest = p95Values.length > 0 ? Math.min(...p95Values) : null
  // Median of the bucket medians: a single honest number instead of 240 comma-separated values.
  const medianSummary = median(populated.map((p) => p.p50 ?? 0))
  const gridValues = [0, 0.25, 0.5, 0.75, 1].map((f) => f * max)

  const chartLabel = series
    ? highest === null
      ? 'Latency chart: no requests in the selected range.'
      : `Latency chart: ${populated.length} of ${points.length} ${bucketLabel(series.bucketMs)} buckets with traffic, ` +
        `from ${new Date(series.from).toLocaleTimeString()} to ${new Date(series.to).toLocaleTimeString()}. ` +
        `Median around ${formatMs(medianSummary ?? 0)}; 95th percentile between ${formatMs(lowest ?? 0)} and ${formatMs(highest)}.`
    : 'Latency chart, loading.'

  return (
    <section aria-labelledby="obs-latency-heading" aria-busy={pending} className="space-y-2">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h3 id="obs-latency-heading" className="text-sm font-semibold text-slate-900">Request latency</h3>
          <p className="text-xs text-slate-500">
            {series
              ? `Median and 95th percentile per ${bucketLabel(series.bucketMs)} bucket, ${points.length} buckets.`
              : 'Median and 95th percentile of finished API requests.'}
          </p>
        </div>
        <div className="flex items-center gap-2">
          <button
            type="button"
            aria-pressed={showTable}
            onClick={() => setShowTable((current) => !current)}
            className="rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50"
          >
            {showTable ? 'Show chart' : 'Show as table'}
          </button>
        </div>
      </div>

      {error && (
        <p role="alert" className="rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700">
          {error}
        </p>
      )}

      {/* Named so it is distinguishable from the tab's own status line, which it is nested inside. */}
      <p role="status" aria-label="Latency trend status" className="text-xs text-slate-500">
        {pending
          ? series
            ? 'Refreshing latency trend…'
            : 'Loading latency trend…'
          : error
            ? series
              ? 'Latency trend is stale: showing the last successful refresh.'
              : 'Latency trend unavailable.'
            : 'Latency trend loaded.'}
      </p>

      {series && series.partial && (
        <p className="rounded-lg border border-amber-200 bg-amber-50 px-4 py-2 text-xs text-amber-800">
          Partial data: this installation only keeps request timings since{' '}
          {series.oldest ? new Date(series.oldest).toLocaleString() : 'the app started'}.
        </p>
      )}

      {series && points.length > 0 && populated.length === 0 && !error ? (
        <p className="rounded-xl border border-dashed border-slate-300 bg-white p-4 text-sm text-slate-500">
          No requests were recorded in this window.
        </p>
      ) : !series ? (
        error ? null : (
          <div aria-hidden="true" className="h-44 animate-pulse rounded-xl border border-slate-200 bg-slate-100" />
        )
      ) : showTable ? (
        <div
          role="region"
          aria-label="Latency buckets table"
          tabIndex={0}
          className="max-h-80 overflow-auto rounded-xl border border-slate-200 bg-white"
        >
          <table className="w-full text-left text-sm text-slate-700">
            <thead>
              <tr className="border-b border-slate-200 text-xs uppercase text-slate-500">
                <th scope="col" className="px-3 py-2 font-medium">Bucket start</th>
                <th scope="col" className="px-3 py-2 text-right font-medium">Requests</th>
                <th scope="col" className="px-3 py-2 text-right font-medium">p50</th>
                <th scope="col" className="px-3 py-2 text-right font-medium">p95</th>
              </tr>
            </thead>
            <tbody>
              {points.map((point) => (
                <tr key={point.bucketStart} className="border-b border-slate-100 last:border-0">
                  <td className="whitespace-nowrap px-3 py-1.5">{new Date(point.bucketStart).toLocaleTimeString()}</td>
                  <td className="px-3 py-1.5 text-right">{point.count}</td>
                  <td className="px-3 py-1.5 text-right">{point.p50 === null ? '—' : formatMs(point.p50)}</td>
                  <td className="px-3 py-1.5 text-right">{point.p95 === null ? '—' : formatMs(point.p95)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : (
        <>
          <p className="sr-only" aria-live="polite">{chartLabel}</p>
          <div className="overflow-hidden rounded-xl border border-slate-200 bg-white p-3">
            <svg
              viewBox={`0 0 ${CHART.width} ${CHART.height}`}
              role="img"
              aria-label={chartLabel}
              className="h-44 w-full"
            >
              {gridValues.map((value) => (
                <g key={value}>
                  <line
                    x1={CHART.left}
                    x2={CHART.width - CHART.right}
                    y1={y(value)}
                    y2={y(value)}
                    stroke={GRID_COLOR}
                    strokeWidth={1}
                  />
                  <text x={CHART.left - 6} y={y(value) + 3} textAnchor="end" fontSize={9} fill={AXIS_COLOR}>
                    {formatMs(value)}
                  </text>
                </g>
              ))}
              <path d={linePath(points, (p) => p.p95, x, y)} fill="none" stroke={P95_COLOR} strokeWidth={1.5} strokeDasharray="4 3" />
              <path d={linePath(points, (p) => p.p50, x, y)} fill="none" stroke={P50_COLOR} strokeWidth={2} />
              {lonePoints(points, (p) => p.p95, x, y).map((dot) => (
                <circle key={`p95-${dot.key}`} cx={dot.cx} cy={dot.cy} r={2.5} fill={P95_COLOR} />
              ))}
              {lonePoints(points, (p) => p.p50, x, y).map((dot) => (
                <circle key={`p50-${dot.key}`} cx={dot.cx} cy={dot.cy} r={2.5} fill={P50_COLOR} />
              ))}
              {points.length > 0 && (
                <>
                  <text x={CHART.left} y={CHART.height - 6} fontSize={9} fill={AXIS_COLOR}>
                    {new Date(points[0].bucketStart).toLocaleTimeString()}
                  </text>
                  <text x={CHART.width - CHART.right} y={CHART.height - 6} textAnchor="end" fontSize={9} fill={AXIS_COLOR}>
                    {new Date(points[points.length - 1].bucketStart).toLocaleTimeString()}
                  </text>
                </>
              )}
            </svg>
            <p className="mt-1 flex flex-wrap gap-4 text-xs text-slate-600">
              <span className="inline-flex items-center gap-1.5">
                <span aria-hidden="true" className="h-0.5 w-4 rounded" style={{ backgroundColor: P50_COLOR }} />
                p50 (median)
              </span>
              <span className="inline-flex items-center gap-1.5">
                <span aria-hidden="true" className="h-0.5 w-4 rounded" style={{ backgroundColor: P95_COLOR }} />
                p95
              </span>
            </p>
          </div>
        </>
      )}
    </section>
  )
}
