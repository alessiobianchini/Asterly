import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { LatencyTrendPanel } from './LatencyTrendPanel'
import { fetchObservabilitySeries } from '../../api/client'
import type { LatencySeriesResponse } from '../../types/api'

vi.mock('../../api/client', () => ({ fetchObservabilitySeries: vi.fn() }))

afterEach(() => vi.clearAllMocks())

function series(overrides: Partial<LatencySeriesResponse> = {}): LatencySeriesResponse {
  return {
    from: '2026-12-06T09:45:00Z',
    to: '2026-12-06T10:00:00Z',
    bucketMs: 5000,
    oldest: '2026-12-06T09:45:00Z',
    partial: false,
    points: [
      { bucketStart: '2026-12-06T09:45:00Z', count: 4, p50: 20, p95: 180 },
      { bucketStart: '2026-12-06T09:45:05Z', count: 0, p50: null, p95: null },
      { bucketStart: '2026-12-06T09:45:10Z', count: 6, p50: 35, p95: 240 },
    ],
    ...overrides,
  }
}

describe('LatencyTrendPanel', () => {
  it('plots the trend and describes it to assistive tech', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series())
    render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)

    const chart = await screen.findByRole('img', { name: /latency chart/i })
    expect(chart.getAttribute('aria-label')).toContain('95th percentile between')
    expect(screen.getByText('p50 (median)')).toBeInTheDocument()
    expect(screen.getByText('p95')).toBeInTheDocument()
  })

  it('asks for a window matching the tab time range', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series())
    const before = Date.now()

    render(<LatencyTrendPanel rangeMinutes={60} refreshToken={0} />)

    await waitFor(() => expect(fetchObservabilitySeries).toHaveBeenCalled())
    const since = Date.parse(vi.mocked(fetchObservabilitySeries).mock.calls[0][0])
    expect(since).toBeGreaterThanOrEqual(before - 3_600_000 - 5_000)
    expect(since).toBeLessThanOrEqual(before - 3_600_000 + 5_000)
  })

  it('reloads when the parent tab refreshes', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series())
    const { rerender } = render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)
    await screen.findByRole('img', { name: /latency chart/i })

    rerender(<LatencyTrendPanel rangeMinutes={15} refreshToken={1} />)

    await waitFor(() => expect(fetchObservabilitySeries).toHaveBeenCalledTimes(2))
  })

  it('marks the chart busy while a refresh is in flight', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValueOnce(series())
    const { rerender } = render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)
    const region = await screen.findByRole('region', { name: /request latency/i })
    // The panel defers its load by a macrotask (LatencyTrendPanel.tsx:121) and derives aria-busy from the
    // settled request key, so a bare read here was true whenever the mocked resolve lost the timer race.
    await waitFor(() => expect(region).toHaveAttribute('aria-busy', 'false'))

    vi.mocked(fetchObservabilitySeries).mockReturnValueOnce(new Promise<LatencySeriesResponse>(() => undefined))
    rerender(<LatencyTrendPanel rangeMinutes={15} refreshToken={1} />)

    // The already-drawn buckets stay on screen during the reload, so the region has to say they are stale.
    await waitFor(() => expect(region).toHaveAttribute('aria-busy', 'true'))
    expect(within(region).getByRole('img', { name: /latency chart/i })).toBeInTheDocument()
  })

  it('says in words that the chart is refreshing, not only via aria-busy', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValueOnce(series())
    const { rerender } = render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)
    const status = await screen.findByRole('status', { name: 'Latency trend status' })
    await waitFor(() => expect(status).toHaveTextContent(/latency trend loaded/i))

    vi.mocked(fetchObservabilitySeries).mockReturnValueOnce(new Promise<LatencySeriesResponse>(() => undefined))
    rerender(<LatencyTrendPanel rangeMinutes={15} refreshToken={1} />)

    // aria-busy alone is not announced by every screen reader, so the stale buckets need a sentence.
    await waitFor(() => expect(status).toHaveTextContent(/refreshing latency trend/i))
  })

  it('says the trend is stale when a refresh fails after a successful load', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValueOnce(series())
    const { rerender } = render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)
    const status = await screen.findByRole('status', { name: 'Latency trend status' })
    await waitFor(() => expect(status).toHaveTextContent(/latency trend loaded/i))

    vi.mocked(fetchObservabilitySeries).mockRejectedValueOnce(new Error('HTTP 503'))
    rerender(<LatencyTrendPanel rangeMinutes={15} refreshToken={1} />)

    // The failed refresh keeps the previous buckets on screen: without this sentence they read as current.
    await waitFor(() => expect(status).toHaveTextContent(/stale/i))
    expect(screen.getByRole('img', { name: /latency chart/i })).toBeInTheDocument()
    expect(status).not.toHaveTextContent(/refreshing/i)
  })

  it('falls back to an accessible table', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series())
    render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)
    await screen.findByRole('img', { name: /latency chart/i })

    fireEvent.click(screen.getByRole('button', { name: /show as table/i }))

    const table = await screen.findByRole('region', { name: 'Latency buckets table' })
    expect(within(table).getAllByRole('row')).toHaveLength(4)
    expect(within(table).getAllByRole('cell', { name: '—' })).toHaveLength(2)
    expect(screen.queryByRole('img', { name: /latency chart/i })).not.toBeInTheDocument()
  })

  it('flags a window the retention only partly covers', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series({ partial: true, oldest: '2026-12-06T09:50:00Z' }))
    render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)

    expect(await screen.findByText(/partial data/i)).toBeInTheDocument()
  })

  it('shows an empty state without an error', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(
      series({ points: [{ bucketStart: '2026-12-06T09:45:00Z', count: 0, p50: null, p95: null }] }),
    )
    render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)

    expect(await screen.findByText(/no requests were recorded in this window/i)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('keeps its failure local and recovers on the next refresh', async () => {
    vi.mocked(fetchObservabilitySeries).mockRejectedValueOnce(new Error('HTTP 503'))
    const { rerender } = render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('HTTP 503')

    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series())
    rerender(<LatencyTrendPanel rangeMinutes={15} refreshToken={1} />)

    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
    expect(await screen.findByRole('img', { name: /latency chart/i })).toBeInTheDocument()
  })

  it('paints from theme tokens so the chart flips with dark mode', async () => {
    vi.mocked(fetchObservabilitySeries).mockResolvedValue(series())
    render(<LatencyTrendPanel rangeMinutes={15} refreshToken={0} />)
    const chart = await screen.findByRole('img', { name: /latency chart/i })

    const strokes = [...chart.querySelectorAll('[stroke]')].map((node) => node.getAttribute('stroke'))
    const fills = [...chart.querySelectorAll('[fill]')].map((node) => node.getAttribute('fill'))
    expect(strokes).toContain('var(--maf-chart-series-a)')
    expect(strokes).toContain('var(--maf-chart-series-b)')
    expect(strokes).toContain('var(--maf-chart-grid)')
    // A literal hex here would not re-map in dark mode: it is the bug this guards.
    expect([...strokes, ...fills].some((value) => /#[0-9a-f]{3,8}/i.test(value ?? ''))).toBe(false)
  })
})
