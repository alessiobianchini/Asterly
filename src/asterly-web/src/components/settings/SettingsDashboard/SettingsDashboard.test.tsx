import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { render, screen, fireEvent, waitFor, cleanup } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { SettingsDashboard } from './SettingsDashboard'
import type { SettingsDashboardStats, SettingsActivityItem } from './SettingsDashboard'

const defaultStats: SettingsDashboardStats = {
  bots: 3,
  rooms: 2,
  endpoints: 1,
  plugins: 4,
}

const emptyStats: SettingsDashboardStats = {
  bots: 0,
  rooms: 0,
  endpoints: 0,
  plugins: 0,
}

const sampleActivity: SettingsActivityItem[] = [
  {
    id: 'act-1',
    action: 'Created bot',
    entity: 'Architect',
    timestamp: '2026-12-01T10:30:00Z',
    type: 'bot',
  },
  {
    id: 'act-2',
    action: 'Updated room',
    entity: '#general',
    timestamp: '2026-12-01T11:45:00Z',
    type: 'room',
  },
  {
    id: 'act-3',
    action: 'Added endpoint',
    entity: 'OpenAI GPT-4o',
    timestamp: '2026-12-02T09:15:00Z',
    type: 'endpoint',
  },
]

function LocationProbe() {
  const location = useLocation()
  return <div data-testid="location-probe">{`${location.pathname}${location.search}`}</div>
}

interface RenderDashboardOptions {
  stats?: SettingsDashboardStats
  recentActivity?: SettingsActivityItem[]
  onExport?: () => void
  onImport?: () => void
  isLoading?: boolean
  isTransferring?: boolean
  initialEntries?: string[]
}

function renderDashboard({
  stats = defaultStats,
  recentActivity = sampleActivity,
  onExport = vi.fn(),
  onImport = vi.fn(),
  isLoading = false,
  isTransferring = false,
  initialEntries = ['/settings'],
}: RenderDashboardOptions = {}) {
  const result = render(
    <MemoryRouter initialEntries={initialEntries}>
      <LocationProbe />
      <SettingsDashboard
        stats={stats}
        recentActivity={recentActivity}
        onExport={onExport}
        onImport={onImport}
        isLoading={isLoading}
        isTransferring={isTransferring}
      />
    </MemoryRouter>,
  )

  return { ...result, onExport, onImport }
}

describe('SettingsDashboard', () => {
  beforeEach(() => {
    vi.clearAllMocks()
  })

  afterEach(() => {
    cleanup()
  })

  it('renders stats cards with counts and links to tabs', () => {
    renderDashboard({ stats: defaultStats })

    const expectedCards: Array<{ label: string; count: number; tab: string }> = [
      { label: 'Bots', count: 3, tab: 'bots' },
      { label: 'Rooms', count: 2, tab: 'rooms' },
      { label: 'LLM Endpoints', count: 1, tab: 'endpoints' },
      { label: 'Plugins & MCP', count: 4, tab: 'plugins' },
    ]

    for (const card of expectedCards) {
      const link = screen.getByRole('link', {
        name: `${card.label}: ${card.count}. Open ${card.label} tab`,
      })
      expect(link).toHaveAttribute('href', `/settings?tab=${card.tab}`)
      expect(link).toHaveTextContent(card.label)
      expect(link).toHaveTextContent(String(card.count))
    }
  })

  it('shows loading state when isLoading is true', () => {
    const { container } = renderDashboard({ stats: defaultStats, isLoading: true })

    const skeletons = container.querySelectorAll('.animate-pulse')
    expect(skeletons).toHaveLength(4)

    expect(
      screen.getByRole('link', { name: 'Bots: loading. Open Bots tab' }),
    ).toBeInTheDocument()
    expect(
      screen.getByRole('link', { name: 'Rooms: loading. Open Rooms tab' }),
    ).toBeInTheDocument()
    expect(
      screen.getByRole('link', { name: 'LLM Endpoints: loading. Open LLM Endpoints tab' }),
    ).toBeInTheDocument()
    expect(
      screen.getByRole('link', { name: 'Plugins & MCP: loading. Open Plugins & MCP tab' }),
    ).toBeInTheDocument()

    expect(screen.getByText('Loading recent activity...')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Export Settings' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Import Settings' })).toBeDisabled()
  })

  it('shows empty state badge when all counts are 0', () => {
    renderDashboard({ stats: emptyStats, isLoading: false })

    expect(screen.getByText('Start here')).toBeInTheDocument()
    expect(
      screen.getByText(
        'No settings are configured yet. Follow these 3 steps to get your workspace ready.',
      ),
    ).toBeInTheDocument()
  })

  it('renders Quick Start wizard with 3 steps', () => {
    renderDashboard()

    expect(screen.getByLabelText('Step 1 of 3')).toHaveTextContent('1/3')

    const stepsList = screen.getByRole('list', { name: 'Quick Start steps' })
    const stepButtons = stepsList.querySelectorAll('button')
    expect(stepButtons).toHaveLength(3)

    expect(stepButtons[0]).toHaveTextContent('Add LLM Endpoint')
    expect(stepButtons[0]).toHaveAttribute('aria-current', 'step')
    expect(stepButtons[1]).toHaveTextContent('Create Bot')
    expect(stepButtons[1]).not.toHaveAttribute('aria-current')
    expect(stepButtons[2]).toHaveTextContent('Create Room')
    expect(stepButtons[2]).not.toHaveAttribute('aria-current')
  })

  it('navigates to tab when Quick Start button is clicked', async () => {
    renderDashboard()

    const ctaButton = screen.getByRole('button', { name: 'Add LLM Endpoint' })
    fireEvent.click(ctaButton)

    await waitFor(() => {
      expect(screen.getByTestId('location-probe')).toHaveTextContent('/settings?tab=endpoints')
    })
  })

  it('keyboard navigation ArrowRight/ArrowLeft on step buttons', () => {
    renderDashboard()

    const stepsList = screen.getByRole('list', { name: 'Quick Start steps' })
    const stepButtons = Array.from(stepsList.querySelectorAll('button'))

    expect(stepButtons[0]).toHaveAttribute('aria-current', 'step')
    expect(screen.getByLabelText('Step 1 of 3')).toHaveTextContent('1/3')

    stepButtons[0].focus()
    fireEvent.keyDown(stepButtons[0], { key: 'ArrowRight' })

    expect(stepButtons[1]).toHaveAttribute('aria-current', 'step')
    expect(stepButtons[1]).toHaveFocus()
    expect(screen.getByLabelText('Step 2 of 3')).toHaveTextContent('2/3')

    fireEvent.keyDown(stepButtons[1], { key: 'ArrowRight' })

    expect(stepButtons[2]).toHaveAttribute('aria-current', 'step')
    expect(stepButtons[2]).toHaveFocus()
    expect(screen.getByLabelText('Step 3 of 3')).toHaveTextContent('3/3')

    fireEvent.keyDown(stepButtons[2], { key: 'ArrowLeft' })

    expect(stepButtons[1]).toHaveAttribute('aria-current', 'step')
    expect(stepButtons[1]).toHaveFocus()
    expect(screen.getByLabelText('Step 2 of 3')).toHaveTextContent('2/3')

    fireEvent.keyDown(stepButtons[1], { key: 'ArrowLeft' })

    expect(stepButtons[0]).toHaveAttribute('aria-current', 'step')
    expect(stepButtons[0]).toHaveFocus()
    expect(screen.getByLabelText('Step 1 of 3')).toHaveTextContent('1/3')
  })

  it('renders recent activity feed with entries', () => {
    renderDashboard({ recentActivity: sampleActivity })

    const feed = screen.getByRole('list', { name: 'Recent activity feed' })
    expect(feed).toBeInTheDocument()

    const formatter = new Intl.DateTimeFormat(undefined, {
      dateStyle: 'medium',
      timeStyle: 'short',
    })

    for (const item of sampleActivity) {
      expect(screen.getByText(item.action)).toBeInTheDocument()
      expect(screen.getByText(item.entity)).toBeInTheDocument()

      const formattedTimestamp = formatter.format(new Date(item.timestamp))
      const timeElement = screen.getByText(formattedTimestamp)
      expect(timeElement).toHaveAttribute('dateTime', item.timestamp)
    }
  })

  it('shows no recent activity empty state', () => {
    renderDashboard({ recentActivity: [], isLoading: false })

    expect(screen.getByText('No recent activity')).toBeInTheDocument()
    expect(screen.queryByRole('list', { name: 'Recent activity feed' })).not.toBeInTheDocument()
  })

  it('renders Export & Import card', () => {
    renderDashboard()

    expect(screen.getByRole('heading', { name: 'Export & Import' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Export Settings' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Import Settings' })).toBeInTheDocument()
  })

  it('calls onExport and onImport callbacks', () => {
    const onExport = vi.fn()
    const onImport = vi.fn()
    renderDashboard({ onExport, onImport })

    fireEvent.click(screen.getByRole('button', { name: 'Export Settings' }))
    expect(onExport).toHaveBeenCalledTimes(1)
    expect(onImport).not.toHaveBeenCalled()

    fireEvent.click(screen.getByRole('button', { name: 'Import Settings' }))
    expect(onImport).toHaveBeenCalledTimes(1)
  })
})
