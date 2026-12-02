import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import { Plus, Trash2, Edit3, RefreshCw } from 'lucide-react'
import SearchableList, {
  type SearchableListBulkAction,
  type SearchableListItem,
  type SearchableListRowAction,
  type SearchableListStatus,
} from './SearchableList'

interface AgentListItem extends SearchableListItem {
  id: string
  name: string
  description: string
  status: SearchableListStatus
}

const BASE_ITEMS: AgentListItem[] = [
  {
    id: 'agent-1',
    name: 'Workspace Architect',
    description: 'Plans repository structure, module boundaries, and service contracts.',
    status: 'active',
  },
  {
    id: 'agent-2',
    name: 'PR Reviewer',
    description: 'Audits pull requests for regressions, test coverage, and token compliance.',
    status: 'active',
  },
  {
    id: 'agent-3',
    name: 'Release Deployer',
    description: 'Coordinates staging rollouts and verifies post-deploy health probes.',
    status: 'error',
  },
  {
    id: 'agent-4',
    name: 'Symbol Indexer',
    description: 'Rebuilds semantic call graphs across TypeScript and C# workspaces.',
    status: 'pending',
  },
  {
    id: 'agent-5',
    name: 'Telemetry Collector',
    description: 'Aggregates latency histograms and structured trace spans.',
    status: 'inactive',
  },
  {
    id: 'agent-6',
    name: 'Security Auditor',
    description: 'Scans dependencies and configuration files for exposed credentials.',
    status: 'active',
  },
  {
    id: 'agent-7',
    name: 'Migration Runner',
    description: 'Executes schema upgrades and validates rollback checkpoints.',
    status: 'pending',
  },
  {
    id: 'agent-8',
    name: 'Docs Synchronizer',
    description: 'Keeps API reference examples aligned with component prop signatures.',
    status: 'inactive',
  },
]

const meta: Meta<typeof SearchableList> = {
  title: 'UI/SearchableList',
  component: SearchableList,
  parameters: {
    layout: 'padded',
    docs: {
      description: {
        component:
          'Accessible, generic searchable list with debounced filtering, roving-tabindex keyboard navigation, single and bulk selection with indeterminate select-all, status badges, and async row/bulk action states.',
      },
    },
  },
  tags: ['autodocs'],
  argTypes: {
    items: {
      control: 'object',
      description: 'Array of items to render and filter in the list',
    },
    searchLabel: {
      control: 'text',
      description: 'Accessible label for the search input',
    },
    searchPlaceholder: {
      control: 'text',
      description: 'Placeholder text displayed inside the search field',
    },
    debounceMs: {
      control: { type: 'number', min: 0, step: 50 },
      description: 'Debounce duration in milliseconds before filtering applies',
    },
    showSelectAll: {
      control: 'boolean',
      description: 'Whether to display the select-all checkbox and item count header',
    },
    isLoading: {
      control: 'boolean',
      description: 'Displays skeleton rows and sets aria-busy when true',
    },
    emptyMessage: {
      control: 'text',
      description: 'Message shown when there are no items or no search matches',
    },
    emptyActionLabel: {
      control: 'text',
      description: 'Label for the optional action button rendered in the empty state',
    },
    ariaLabel: {
      control: 'text',
      description: 'Accessible name for the list region and grid',
    },
    className: {
      control: 'text',
      description: 'Additional Tailwind CSS classes applied to the outer container',
    },
    onSelectionChange: {
      action: 'onSelectionChange',
      description: 'Callback invoked with the updated array of selected item IDs',
    },
    onRowClick: {
      action: 'onRowClick',
      description: 'Callback invoked when a non-interactive area of a row is clicked',
    },
    onEmptyAction: {
      action: 'onEmptyAction',
      description: 'Callback invoked when the empty-state action button is clicked',
    },
  },
}

export default meta
type Story = StoryObj<typeof SearchableList>

export const Default: Story = {
  args: {
    items: BASE_ITEMS,
    searchLabel: 'Search agents',
    searchPlaceholder: 'Search by name, description, or status...',
    ariaLabel: 'Agents directory',
    showSelectAll: true,
    debounceMs: 300,
  },
}

function SelectionDemo() {
  const [selectedIds, setSelectedIds] = useState<string[]>(['agent-1', 'agent-4'])
  const [lastAction, setLastAction] = useState<string>('Select rows to test bulk actions.')

  const bulkActions: SearchableListBulkAction<AgentListItem>[] = [
    {
      id: 'activate',
      label: 'Enable selected',
      icon: <Plus className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'primary',
      onAction: (selectedItems) => {
        setLastAction(
          `Enabled ${selectedItems.length} item(s): ${selectedItems.map((item) => item.name).join(', ')}`,
        )
      },
    },
    {
      id: 'delete',
      label: 'Remove selected',
      icon: <Trash2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'danger',
      onAction: (selectedItems) => {
        setLastAction(
          `Removed ${selectedItems.length} item(s): ${selectedItems.map((item) => item.name).join(', ')}`,
        )
        setSelectedIds([])
      },
    },
  ]

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-3 py-2 text-xs text-[var(--maf-ink-soft)]">
        <span>{lastAction}</span>
        <span className="font-medium text-indigo-700">{selectedIds.length} selected</span>
      </div>
      <SearchableList
        items={BASE_ITEMS}
        selectedIds={selectedIds}
        onSelectionChange={setSelectedIds}
        bulkActions={bulkActions}
        searchLabel="Search selectable agents"
        searchPlaceholder="Filter selectable agents..."
        ariaLabel="Selectable agents list"
      />
    </div>
  )
}

export const WithSelection: Story = {
  render: () => <SelectionDemo />,
}

function RowActionsDemo() {
  const [items, setItems] = useState<AgentListItem[]>(BASE_ITEMS)
  const [statusNotice, setStatusNotice] = useState<string>(
    'Use row actions to edit, retry errors, or remove items.',
  )

  const rowActions: SearchableListRowAction<AgentListItem>[] = [
    {
      id: 'edit',
      label: 'Edit',
      icon: <Edit3 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'default',
      onAction: (item) => {
        setStatusNotice(`Editing "${item.name}" (${item.id}).`)
      },
    },
    {
      id: 'retry',
      label: 'Retry',
      icon: <RefreshCw className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'primary',
      hidden: (item) => item.status !== 'error',
      onAction: (item) => {
        setItems((prev) =>
          prev.map((entry) => (entry.id === item.id ? { ...entry, status: 'active' } : entry)),
        )
        setStatusNotice(`Retried "${item.name}" and restored active status.`)
      },
    },
    {
      id: 'delete',
      label: 'Delete',
      icon: <Trash2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'danger',
      disabled: (item) => item.status === 'pending',
      onAction: (item) => {
        setItems((prev) => prev.filter((entry) => entry.id !== item.id))
        setStatusNotice(`Deleted "${item.name}".`)
      },
    },
  ]

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-3 py-2 text-xs text-[var(--maf-ink-soft)]">
        <span>{statusNotice}</span>
        {items.length < BASE_ITEMS.length ? (
          <button
            type="button"
            onClick={() => {
              setItems(BASE_ITEMS)
              setStatusNotice('Restored all default agents.')
            }}
            className="inline-flex items-center gap-1.5 rounded-md border border-[var(--maf-line)] bg-[var(--maf-surface)] px-2.5 py-1 text-xs font-medium text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)]"
          >
            <RefreshCw className="h-3.5 w-3.5" aria-hidden="true" />
            <span>Reset list</span>
          </button>
        ) : null}
      </div>
      <SearchableList
        items={items}
        rowActions={rowActions}
        showSelectAll={false}
        onRowClick={(item) => setStatusNotice(`Clicked row "${item.name}".`)}
        searchLabel="Search agents with actions"
        searchPlaceholder="Filter agents..."
        ariaLabel="Agents with row actions"
      />
    </div>
  )
}

export const WithRowActions: Story = {
  render: () => <RowActionsDemo />,
}

export const WithCustomRender: Story = {
  render: () => (
    <SearchableList
      items={BASE_ITEMS}
      searchLabel="Search custom rows"
      searchPlaceholder="Filter agents by keyword..."
      ariaLabel="Custom rendered agents list"
      renderRow={(item, { isSelected, isFocused, isLoading }) => (
        <div className="flex min-w-0 items-center justify-between gap-3">
          <div className="min-w-0 space-y-0.5">
            <div className="flex items-center gap-2">
              <span className="truncate text-sm font-semibold text-[var(--maf-ink)]">
                {item.name}
              </span>
              <span className="rounded-md border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-1.5 py-0.5 font-mono text-xs text-[var(--maf-ink-muted)]">
                {item.id}
              </span>
              {isSelected ? (
                <span className="rounded-full bg-indigo-50 px-2 py-0.5 text-xs font-medium text-indigo-700">
                  Selected
                </span>
              ) : null}
              {isFocused ? (
                <span className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600">
                  Focused
                </span>
              ) : null}
            </div>
            <p className="truncate text-xs text-[var(--maf-ink-muted)]">{item.description}</p>
          </div>
          {isLoading ? (
            <span className="inline-flex items-center gap-1 text-xs text-[var(--maf-ink-muted)]">
              <RefreshCw className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
              <span>Syncing</span>
            </span>
          ) : null}
        </div>
      )}
    />
  ),
}

export const Loading: Story = {
  args: {
    items: BASE_ITEMS,
    isLoading: true,
    showSelectAll: true,
    searchLabel: 'Search loading list',
    searchPlaceholder: 'Loading agents...',
    ariaLabel: 'Loading agents list',
  },
}

function EmptyDemo() {
  const [items, setItems] = useState<AgentListItem[]>([])

  return (
    <div className="space-y-3">
      {items.length > 0 ? (
        <div className="flex items-center justify-end">
          <button
            type="button"
            onClick={() => setItems([])}
            className="inline-flex items-center gap-1.5 rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface)] px-3 py-1.5 text-xs font-medium text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)]"
          >
            <Trash2 className="h-3.5 w-3.5" aria-hidden="true" />
            <span>Clear items</span>
          </button>
        </div>
      ) : null}
      <SearchableList
        items={items}
        emptyMessage="No agents configured in this workspace yet."
        emptyActionLabel="Add sample agents"
        onEmptyAction={() => setItems(BASE_ITEMS.slice(0, 3))}
        searchLabel="Search empty list"
        searchPlaceholder="Search agents..."
        ariaLabel="Empty agents list"
      />
    </div>
  )
}

export const Empty: Story = {
  render: () => <EmptyDemo />,
}

function AsyncBulkActionDemo() {
  const [items, setItems] = useState<AgentListItem[]>(BASE_ITEMS)
  const [selectedIds, setSelectedIds] = useState<string[]>(['agent-3', 'agent-4'])
  const [loadingIds, setLoadingIds] = useState<string[]>([])
  const [feedback, setFeedback] = useState<string>(
    'Trigger a bulk action to observe async loading states on selected rows.',
  )

  const bulkActions: SearchableListBulkAction<AgentListItem>[] = [
    {
      id: 'sync-activate',
      label: 'Sync & Activate',
      icon: <RefreshCw className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'primary',
      onAction: async (selectedItems, ids) => {
        setLoadingIds(ids)
        setFeedback(`Syncing ${selectedItems.length} selected agent(s)...`)
        await new Promise((resolve) => window.setTimeout(resolve, 1200))
        setItems((prev) =>
          prev.map((item) => (ids.includes(item.id) ? { ...item, status: 'active' } : item)),
        )
        setLoadingIds([])
        setSelectedIds([])
        setFeedback(`Activated ${selectedItems.length} agent(s).`)
      },
    },
    {
      id: 'bulk-delete',
      label: 'Delete selected',
      icon: <Trash2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'danger',
      onAction: async (selectedItems, ids) => {
        setLoadingIds(ids)
        setFeedback(`Deleting ${selectedItems.length} selected agent(s)...`)
        await new Promise((resolve) => window.setTimeout(resolve, 1000))
        setItems((prev) => prev.filter((item) => !ids.includes(item.id)))
        setLoadingIds([])
        setSelectedIds([])
        setFeedback(`Deleted ${selectedItems.length} agent(s).`)
      },
    },
  ]

  return (
    <div className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-3 py-2 text-xs text-[var(--maf-ink-soft)]">
        <span>{feedback}</span>
        <button
          type="button"
          onClick={() => {
            setItems(BASE_ITEMS)
            setSelectedIds(['agent-3', 'agent-4'])
            setLoadingIds([])
            setFeedback('Reset items and selection.')
          }}
          className="inline-flex items-center gap-1.5 rounded-md border border-[var(--maf-line)] bg-[var(--maf-surface)] px-2.5 py-1 text-xs font-medium text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)]"
        >
          <Plus className="h-3.5 w-3.5" aria-hidden="true" />
          <span>Reset demo</span>
        </button>
      </div>
      <SearchableList
        items={items}
        selectedIds={selectedIds}
        onSelectionChange={setSelectedIds}
        loadingIds={loadingIds}
        bulkActions={bulkActions}
        searchLabel="Search agents for async bulk actions"
        searchPlaceholder="Filter agents..."
        ariaLabel="Agents list with async bulk actions"
      />
    </div>
  )
}

export const WithAsyncBulkAction: Story = {
  render: () => <AsyncBulkActionDemo />,
}
