import type { Meta, StoryObj } from '@storybook/react'
import { useState, type ComponentType } from 'react'
import { MemoryRouter } from 'react-router-dom'
import { Activity, Bot, Download, Hash, Plug, Server, Upload } from 'lucide-react'
import { SettingsDashboard } from './SettingsDashboard'
import type { SettingsActivityItem, SettingsDashboardStats } from './SettingsDashboard'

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

const meta: Meta<typeof SettingsDashboard> = {
  title: 'Settings/SettingsDashboard',
  component: SettingsDashboard,
  decorators: [
    (Story: ComponentType) => (
      <MemoryRouter initialEntries={['/settings']}>
        <Story />
      </MemoryRouter>
    ),
  ],
  parameters: {
    layout: 'padded',
    docs: {
      description: {
        component:
          'Overview dashboard for workspace settings showing resource counts (bots, rooms, LLM endpoints, plugins), an interactive Quick Start wizard with empty-state highlighting, recent configuration activity, and JSON export/import controls.',
      },
    },
  },
  tags: ['autodocs'],
  argTypes: {
    stats: {
      control: 'object',
      description: 'Counts of configured bots, rooms, LLM endpoints, and plugins',
    },
    recentActivity: {
      control: 'object',
      description: 'Recent configuration activity entries (capped at the latest 5 in the UI)',
    },
    isLoading: {
      control: 'boolean',
      description: 'Shows skeleton placeholders and loading indicators when true',
    },
    isTransferring: {
      control: 'boolean',
      description: 'Disables export/import buttons and displays transfer progress status when true',
    },
    onExport: {
      action: 'onExport',
      description: 'Callback invoked when Export Settings is clicked',
    },
    onImport: {
      action: 'onImport',
      description: 'Callback invoked when Import Settings is clicked',
    },
  },
  args: {
    stats: defaultStats,
    recentActivity: sampleActivity,
    isLoading: false,
    isTransferring: false,
    onExport: () => {},
    onImport: () => {},
  },
}

export default meta
type Story = StoryObj<typeof SettingsDashboard>

export const Default: Story = {
  args: {
    stats: defaultStats,
    recentActivity: sampleActivity,
    isLoading: false,
    isTransferring: false,
  },
}

export const EmptyState: Story = {
  args: {
    stats: emptyStats,
    recentActivity: [],
    isLoading: false,
    isTransferring: false,
  },
}

export const Loading: Story = {
  args: {
    stats: defaultStats,
    recentActivity: sampleActivity,
    isLoading: true,
    isTransferring: false,
  },
}

function ActivityDashboardDemo() {
  const [activities, setActivities] = useState<SettingsActivityItem[]>(sampleActivity)
  const [lastNotice, setLastNotice] = useState<string>(
    'Showing recent configuration updates across bots, rooms, and endpoints.',
  )

  const handleAppendPluginActivity = () => {
    const nextItem: SettingsActivityItem = {
      id: `act-${activities.length + 1}`,
      action: 'Enabled plugin',
      entity: 'GitHub MCP',
      timestamp: '2026-12-02T14:20:00Z',
      type: 'plugin',
    }
    setActivities((prev) => [nextItem, ...prev])
    setLastNotice('Added plugin activity entry.')
  }

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-3 py-2 text-xs text-[var(--maf-ink-soft)]">
        <div className="flex flex-wrap items-center gap-3">
          <span className="inline-flex items-center gap-1.5 font-medium text-[var(--maf-ink)]">
            <Activity className="h-3.5 w-3.5 text-indigo-600" aria-hidden="true" />
            {activities.length} activity entries
          </span>
          <span className="inline-flex items-center gap-1">
            <Bot className="h-3.5 w-3.5" aria-hidden="true" />
            {defaultStats.bots}
          </span>
          <span className="inline-flex items-center gap-1">
            <Hash className="h-3.5 w-3.5" aria-hidden="true" />
            {defaultStats.rooms}
          </span>
          <span className="inline-flex items-center gap-1">
            <Server className="h-3.5 w-3.5" aria-hidden="true" />
            {defaultStats.endpoints}
          </span>
          <span className="inline-flex items-center gap-1">
            <Plug className="h-3.5 w-3.5" aria-hidden="true" />
            {defaultStats.plugins}
          </span>
          <span>{lastNotice}</span>
        </div>
        <div className="flex items-center gap-2">
          <button
            type="button"
            onClick={handleAppendPluginActivity}
            className="inline-flex items-center gap-1 rounded-md border border-[var(--maf-line)] bg-[var(--maf-surface)] px-2.5 py-1 text-xs font-medium text-[var(--maf-ink)] hover:bg-[var(--maf-surface-raised)]"
          >
            <Plug className="h-3.5 w-3.5" aria-hidden="true" />
            Add plugin update
          </button>
          {activities.length !== sampleActivity.length ? (
            <button
              type="button"
              onClick={() => {
                setActivities(sampleActivity)
                setLastNotice('Reset to 3 sample activity entries.')
              }}
              className="inline-flex items-center gap-1 rounded-md border border-[var(--maf-line)] bg-[var(--maf-surface)] px-2.5 py-1 text-xs font-medium text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-raised)]"
            >
              Reset
            </button>
          ) : null}
        </div>
      </div>

      <SettingsDashboard
        stats={defaultStats}
        recentActivity={activities}
        isLoading={false}
        isTransferring={false}
        onExport={() => setLastNotice('Triggered settings export.')}
        onImport={() => setLastNotice('Triggered settings import.')}
      />
    </div>
  )
}

export const WithActivity: Story = {
  render: () => <ActivityDashboardDemo />,
}

function TransferringDashboardDemo() {
  const [isTransferring, setIsTransferring] = useState(true)

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-3 py-2 text-xs text-[var(--maf-ink-soft)]">
        <div className="flex items-center gap-3">
          <span className="inline-flex items-center gap-1.5 font-medium text-[var(--maf-ink)]">
            <Download className="h-3.5 w-3.5 text-indigo-600" aria-hidden="true" />
            <Upload className="h-3.5 w-3.5 text-indigo-600" aria-hidden="true" />
            {isTransferring ? 'Transfer in progress (buttons disabled)' : 'Ready for export or import'}
          </span>
        </div>
        <button
          type="button"
          onClick={() => setIsTransferring((prev) => !prev)}
          className="inline-flex items-center gap-1.5 rounded-md border border-[var(--maf-line)] bg-[var(--maf-surface)] px-2.5 py-1 text-xs font-medium text-[var(--maf-ink)] hover:bg-[var(--maf-surface-raised)]"
        >
          {isTransferring ? 'Complete transfer' : 'Simulate transferring'}
        </button>
      </div>

      <SettingsDashboard
        stats={defaultStats}
        recentActivity={sampleActivity}
        isLoading={false}
        isTransferring={isTransferring}
        onExport={() => setIsTransferring(true)}
        onImport={() => setIsTransferring(true)}
      />
    </div>
  )
}

export const WithTransferring: Story = {
  render: () => <TransferringDashboardDemo />,
}
