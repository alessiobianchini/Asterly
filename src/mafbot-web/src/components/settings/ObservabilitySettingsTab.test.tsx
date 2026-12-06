import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { ObservabilitySettingsTab } from './ObservabilitySettingsTab'
import { fetchObservabilityLogs, fetchObservabilityMetrics, fetchObservabilityTraces } from '../../api/client'

vi.mock('../../api/client', () => ({
  fetchObservabilityMetrics: vi.fn(),
  fetchObservabilityTraces: vi.fn(),
  fetchObservabilityLogs: vi.fn(),
}))

afterEach(() => vi.clearAllMocks())

function mockData() {
  vi.mocked(fetchObservabilityMetrics).mockResolvedValue({
    startedAt: '2026-12-06T08:00:00Z',
    metrics: [
      { name: 'mafbot.runs.started', kind: 'counter', total: 23, sum: null, parts: [] },
      { name: 'mafbot.tool.calls', kind: 'counter', total: 89, sum: null, parts: [{ label: 'status=ok', value: 87 }, { label: 'status=failed', value: 2 }] },
    ],
  })
  vi.mocked(fetchObservabilityTraces).mockResolvedValue([
    { startedAt: '2026-12-06T10:00:00Z', method: 'GET', path: '/api/rooms', statusCode: 200, durationMs: 245, traceId: 't1' },
    { startedAt: '2026-12-06T10:00:01Z', method: 'POST', path: '/api/bots', statusCode: 500, durationMs: 12, traceId: 't2' },
  ])
  vi.mocked(fetchObservabilityLogs).mockResolvedValue({
    available: true,
    entries: [{ timestamp: '2026-12-06T10:00:00Z', level: 'Error', category: 'MAFBot.Plugins', message: 'Plugin crashed' }],
  })
}

describe('ObservabilitySettingsTab', () => {
  it('shows metric cards with their breakdown, recent requests and log entries', async () => {
    mockData()
    render(<ObservabilitySettingsTab />)

    expect(await screen.findByText('Runs started')).toBeInTheDocument()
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
    await screen.findByText('Runs started')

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
    render(<ObservabilitySettingsTab />)

    expect(await screen.findByText(/no api requests in the selected range/i)).toBeInTheDocument()
    expect(await screen.findByText(/no log file was found/i)).toBeInTheDocument()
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
