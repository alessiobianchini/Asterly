import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { ObservabilitySettingsTab } from './ObservabilitySettingsTab'
import { fetchObservabilityLogs, fetchObservabilityMetrics, fetchObservabilitySeries, fetchObservabilityTraces } from '../../api/client'

vi.mock('../../api/client', () => ({
  fetchObservabilityMetrics: vi.fn(),
  fetchObservabilityTraces: vi.fn(),
  fetchObservabilityLogs: vi.fn(),
  fetchObservabilitySeries: vi.fn(),
}))

afterEach(() => vi.clearAllMocks())

function mockData() {
  vi.mocked(fetchObservabilitySeries).mockResolvedValue({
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
  })
  vi.mocked(fetchObservabilityMetrics).mockResolvedValue({
    startedAt: '2026-12-06T08:00:00Z',
    metrics: [
      { name: 'asterly.runs.started', kind: 'counter', total: 23, sum: null, parts: [] },
      { name: 'asterly.tool.calls', kind: 'counter', total: 89, sum: null, parts: [{ label: 'status=ok', value: 87 }, { label: 'status=failed', value: 2 }] },
    ],
  })
  vi.mocked(fetchObservabilityTraces).mockResolvedValue([
    { startedAt: '2026-12-06T10:00:00Z', method: 'GET', path: '/api/rooms', statusCode: 200, durationMs: 245, traceId: 't1' },
    { startedAt: '2026-12-06T10:00:01Z', method: 'POST', path: '/api/bots', statusCode: 500, durationMs: 12, traceId: 't2' },
  ])
  vi.mocked(fetchObservabilityLogs).mockResolvedValue({
    available: true,
    entries: [{ timestamp: '2026-12-06T10:00:00Z', level: 'Error', category: 'Asterly.Plugins', message: 'Plugin crashed' }],
  })
}

describe('ObservabilitySettingsTab', () => {
  it('shows metric cards with their breakdown, recent requests and log entries', async () => {
    mockData()
    render(<ObservabilitySettingsTab />)

    expect(await screen.findByText(/^Updated /)).toBeInTheDocument()
    const tools = screen.getByText('Tool calls').closest('li')!
    expect(within(tools).getByText('89')).toBeInTheDocument()
    expect(within(tools).getByText(/ok: 87 · failed: 2/)).toBeInTheDocument()
    expect(screen.getByRole('cell', { name: '/api/bots' })).toBeInTheDocument()
    expect(screen.getByRole('cell', { name: '500' })).toBeInTheDocument()
    expect(within(screen.getByRole('log', { name: 'Log entries' })).getByText('Plugin crashed')).toBeInTheDocument()
  })

  it('asks for the selected levels and text, and for the chosen range', async () => {
    mockData()
    render(<ObservabilitySettingsTab />)
    await screen.findByText(/^Updated /)

    fireEvent.click(screen.getByLabelText('Information'))
    fireEvent.click(screen.getByLabelText('Critical'))
    fireEvent.change(screen.getByLabelText('Search log'), { target: { value: 'crash' } })

    await waitFor(() => {
      const last = vi.mocked(fetchObservabilityLogs).mock.calls.at(-1)![0]
      expect(last.levels).toEqual(['Warning', 'Error', 'Information'])
      expect(last.query).toBe('crash')
    })
  })

  it('explains empty states', async () => {
    vi.mocked(fetchObservabilityMetrics).mockResolvedValue({ startedAt: '2026-12-06T08:00:00Z', metrics: [] })
    vi.mocked(fetchObservabilityTraces).mockResolvedValue([])
    vi.mocked(fetchObservabilityLogs).mockResolvedValue({ available: false, entries: [] })
    vi.mocked(fetchObservabilitySeries).mockResolvedValue({
      from: '2026-12-06T09:45:00Z',
      to: '2026-12-06T10:00:00Z',
      bucketMs: 5000,
      oldest: '2026-12-06T09:50:00Z',
      partial: true,
      points: [{ bucketStart: '2026-12-06T09:45:00Z', count: 0, p50: null, p95: null }],
    })
    render(<ObservabilitySettingsTab />)

    expect(await screen.findByText(/no api requests in the selected range/i)).toBeInTheDocument()
    expect(await screen.findByText(/no log file was found/i)).toBeInTheDocument()
    expect(await screen.findByText(/no requests were recorded in this window/i)).toBeInTheDocument()
    expect(await screen.findByText(/partial data/i)).toBeInTheDocument()
  })

  it('announces the loading state before the first response arrives', () => {
    const never = new Promise<never>(() => undefined)
    vi.mocked(fetchObservabilityMetrics).mockReturnValue(never)
    vi.mocked(fetchObservabilityTraces).mockReturnValue(never)
    vi.mocked(fetchObservabilityLogs).mockReturnValue(never)
    vi.mocked(fetchObservabilitySeries).mockReturnValue(never)
    render(<ObservabilitySettingsTab />)

    // The skeletons alone are silent for a screen reader, so the announcement must be a live status.
    // Named because the nested latency panel announces its own status line inside the same section.
    expect(screen.getByRole('status', { name: 'Observability status' })).toHaveTextContent(/loading observability data/i)
    expect(screen.getByRole('region', { name: 'Observability' })).toHaveAttribute('aria-busy', 'true')
  })

  it('re-announces loading on a range change instead of leaving stale rows looking current', async () => {
    mockData()
    render(<ObservabilitySettingsTab />)
    await screen.findByText(/^Updated /)
    expect(screen.getByRole('status', { name: 'Observability status' })).toHaveTextContent(/observability data loaded/i)
    expect(screen.getByRole('region', { name: 'Observability' })).toHaveAttribute('aria-busy', 'false')

    vi.mocked(fetchObservabilityMetrics).mockReturnValueOnce(new Promise<never>(() => undefined))
    vi.mocked(fetchObservabilityTraces).mockReturnValueOnce(new Promise<never>(() => undefined))
    vi.mocked(fetchObservabilityLogs).mockReturnValueOnce(new Promise<never>(() => undefined))
    fireEvent.change(screen.getByLabelText('Time range'), { target: { value: '60' } })

    // The previous window's rows are still on screen: they must not keep presenting themselves as current.
    await waitFor(() => expect(screen.getByRole('status', { name: 'Observability status' })).toHaveTextContent(/loading observability data/i))
    expect(screen.getByRole('cell', { name: '/api/rooms' })).toBeInTheDocument()
    expect(screen.getByRole('region', { name: 'Observability' })).toHaveAttribute('aria-busy', 'true')
  })

  it('marks the rows stale when a refresh fails after a successful load', async () => {
    mockData()
    render(<ObservabilitySettingsTab />)
    await screen.findByText(/^Updated /)

    vi.mocked(fetchObservabilityMetrics).mockRejectedValueOnce(new Error('HTTP 503'))
    fireEvent.click(screen.getByRole('button', { name: /refresh/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent('HTTP 503')
    expect(screen.getByRole('status', { name: 'Observability status' })).toHaveTextContent(/out of date/i)
    expect(screen.getByRole('region', { name: 'Observability' })).toHaveAttribute('aria-busy', 'false')
  })

  it('shows an alert when loading fails and recovers on refresh', async () => {
    mockData()
    vi.mocked(fetchObservabilityMetrics).mockRejectedValueOnce(new Error('HTTP 500'))
    render(<ObservabilitySettingsTab />)

    expect(await screen.findByRole('alert')).toHaveTextContent('HTTP 500')
    fireEvent.click(screen.getByRole('button', { name: /refresh/i }))

    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  })
})
