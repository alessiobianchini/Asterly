import { afterEach, describe, expect, it, vi } from 'vitest'
import { render, screen, waitFor, within } from '@testing-library/react'
import { PluginUsageTable } from './PluginUsageTable'
import { fetchPluginUsage } from '../../api/client'
import type { PluginResponse, PluginUsageResponse } from '../../types/api'

vi.mock('../../api/client', () => ({ fetchPluginUsage: vi.fn() }))

afterEach(() => vi.clearAllMocks())

const plugins: PluginResponse[] = [
  {
    id: 'p1',
    name: 'cli-agent',
    kind: 'stdio',
    endpointOrCommand: 'agy',
    isEnabled: true,
    configJson: '{}',
    createdAt: '2026-12-01T00:00:00Z',
  },
  {
    id: 'p2',
    name: 'web-search',
    kind: 'http',
    endpointOrCommand: 'https://example.invalid',
    isEnabled: true,
    configJson: '{}',
    createdAt: '2026-12-01T00:00:00Z',
  },
]

function usage(overrides: Partial<PluginUsageResponse> = {}): PluginUsageResponse {
  return {
    byPlugin: [
      { name: 'cli-agent', calls: 7, failures: 1, lastUsedAt: '2026-12-14T11:14:00Z' },
      { name: 'unknown', calls: 3, failures: 0, lastUsedAt: '2026-12-14T04:21:00Z' },
    ],
    byBot: [{ name: 'Scout', calls: 10, failures: 1, lastUsedAt: '2026-12-14T11:14:00Z' }],
    ...overrides,
  }
}

describe('PluginUsageTable', () => {
  it('labels the table and shows calls, failures and last used per plugin', async () => {
    vi.mocked(fetchPluginUsage).mockResolvedValue(usage())
    render(<PluginUsageTable plugins={plugins} />)

    const region = await screen.findByRole('region', { name: /plugin usage/i })
    // Gate on the rows, not on the section: the section is already role "region" on the first
    // render, before the deferred load settles, so getAllByRole('row') would race the state update.
    const rows = await within(region).findAllByRole('row')
    expect(within(rows[0]).getAllByRole('columnheader').map((h) => h.textContent)).toEqual([
      'Plugin',
      'Calls',
      'Failures',
      'Last used',
    ])
    const cliRow = within(region).getByRole('row', { name: /cli-agent/ })
    expect(within(cliRow).getByRole('cell', { name: '7' })).toBeInTheDocument()
    expect(within(cliRow).getByRole('cell', { name: '1' })).toBeInTheDocument()
    // The timestamp must be machine-readable, not only a locale string.
    expect(within(cliRow).getAllByRole('cell').at(-1)?.querySelector('time')).toHaveAttribute(
      'datetime',
      '2026-12-14T11:14:00Z',
    )
  })

  it('flags an enabled plugin that has no usage rows at all', async () => {
    vi.mocked(fetchPluginUsage).mockResolvedValue({
      byPlugin: [{ name: 'cli-agent', calls: 2, failures: 0, lastUsedAt: '2026-12-14T10:00:00Z' }],
      byBot: [],
    })
    render(<PluginUsageTable plugins={plugins} />)

    // AC3: enabled-but-never-used must be visible, not silently absent from the table. Await the row
    // itself — the section is role "region" from the first render, before the deferred load settles.
    expect(await screen.findByRole('row', { name: /web-search/ })).toHaveTextContent('never used')
  })

  it('groups legacy entries without a plugin as "unknown" without breaking', async () => {
    vi.mocked(fetchPluginUsage).mockResolvedValue(usage())
    render(<PluginUsageTable plugins={plugins} />)

    const unknownRow = await screen.findByRole('row', { name: /unknown/i })
    expect(within(unknownRow).getByRole('cell', { name: '3' })).toBeInTheDocument()
  })

  it('shows the per-bot rows the summary returns', async () => {
    vi.mocked(fetchPluginUsage).mockResolvedValue(usage())
    render(<PluginUsageTable plugins={plugins} />)

    expect(await screen.findByRole('row', { name: /Scout/ })).toHaveTextContent('10')
  })

  it('announces the loading state before the first response arrives', () => {
    vi.mocked(fetchPluginUsage).mockReturnValue(new Promise<PluginUsageResponse>(() => undefined))
    render(<PluginUsageTable plugins={plugins} />)

    // The skeleton is decorative (aria-hidden), so the announcement must come from a live status.
    expect(screen.getByRole('status')).toHaveTextContent(/loading plugin usage/i)
    expect(screen.getByRole('region', { name: /plugin usage/i })).toHaveAttribute('aria-busy', 'true')
  })

  it('re-announces loading on a range change and marks the stale rows busy', async () => {
    vi.mocked(fetchPluginUsage).mockResolvedValueOnce(usage())
    const { rerender } = render(<PluginUsageTable plugins={plugins} from="2026-12-01" />)
    const table = await screen.findByRole('table', { name: 'By plugin' })
    expect(table).toHaveAttribute('aria-busy', 'false')
    expect(screen.getByRole('status')).toHaveTextContent(/plugin usage loaded/i)

    vi.mocked(fetchPluginUsage).mockReturnValueOnce(new Promise<PluginUsageResponse>(() => undefined))
    rerender(<PluginUsageTable plugins={plugins} from="2026-12-15" />)

    // The previous rows stay on screen, so they must not keep presenting themselves as current.
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent(/loading plugin usage/i))
    expect(screen.getByRole('row', { name: /cli-agent/ })).toBeInTheDocument()
    expect(screen.getAllByRole('table').every((t) => t.getAttribute('aria-busy') === 'true')).toBe(true)
  })

  it('shows an empty state instead of a blank table when nothing was recorded', async () => {
    vi.mocked(fetchPluginUsage).mockResolvedValue({ byPlugin: [], byBot: [] })
    render(<PluginUsageTable plugins={[]} />)

    expect(await screen.findByText(/no tool calls recorded yet/i)).toBeInTheDocument()
    expect(screen.queryByRole('table')).not.toBeInTheDocument()
  })

  it('reports the server error rather than an empty table when the summary fails', async () => {
    vi.mocked(fetchPluginUsage).mockRejectedValue(new Error('from must not be after to.'))
    render(<PluginUsageTable plugins={plugins} />)

    expect(await screen.findByRole('alert')).toHaveTextContent('from must not be after to.')
  })
})
