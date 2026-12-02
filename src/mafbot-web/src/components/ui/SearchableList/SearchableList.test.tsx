import { useState } from 'react'
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest'
import { act, fireEvent, render, screen } from '@testing-library/react'
import {
  SearchableList,
  type SearchableListBulkAction,
  type SearchableListItem,
  type SearchableListRowAction,
} from './SearchableList'

interface TestItem extends SearchableListItem {
  id: string
  name: string
  description?: string
  status?: 'active' | 'inactive' | 'error' | 'pending'
}

const SAMPLE_ITEMS: TestItem[] = [
  { id: '1', name: 'Architect', description: 'Designs systems', status: 'active' },
  { id: '2', name: 'Reviewer', description: 'Checks pull requests', status: 'inactive' },
  { id: '3', name: 'Deployer', description: 'Releases builds', status: 'error' },
  { id: '4', name: 'Indexer', description: 'Indexes workspace', status: 'pending' },
]

describe('SearchableList', () => {
  beforeEach(() => {
    vi.useFakeTimers()
  })

  afterEach(() => {
    vi.useRealTimers()
  })

  it('renders items, status badges, and accessible landmarks', () => {
    render(<SearchableList items={SAMPLE_ITEMS} ariaLabel="Agents" searchLabel="Filter agents" />)

    expect(screen.getByRole('grid', { name: 'Agents' })).toBeInTheDocument()
    expect(screen.getByLabelText('Filter agents')).toBeInTheDocument()
    expect(screen.getAllByRole('row')).toHaveLength(4)

    expect(screen.getByText('Active')).toBeInTheDocument()
    expect(screen.getByText('Inactive')).toBeInTheDocument()
    expect(screen.getByText('Error')).toBeInTheDocument()
    expect(screen.getByText('Pending')).toBeInTheDocument()
  })

  it('debounces search filtering by 300ms default and clears on Escape', () => {
    render(
      <SearchableList
        items={SAMPLE_ITEMS}
        searchLabel="Search agents"
        searchPlaceholder="Type to filter..."
      />,
    )

    const input = screen.getByPlaceholderText('Type to filter...')
    fireEvent.change(input, { target: { value: 'arch' } })

    // Not filtered yet before debounce window elapses
    expect(screen.getAllByRole('row')).toHaveLength(4)

    act(() => {
      vi.advanceTimersByTime(299)
    })
    expect(screen.getAllByRole('row')).toHaveLength(4)

    act(() => {
      vi.advanceTimersByTime(1)
    })
    expect(screen.getAllByRole('row')).toHaveLength(1)
    expect(screen.getByText('Architect')).toBeInTheDocument()

    // Esc clears search immediately
    fireEvent.keyDown(input, { key: 'Escape' })
    expect(input).toHaveValue('')
    expect(screen.getAllByRole('row')).toHaveLength(4)
  })

  it('supports keyboard navigation with ArrowDown, ArrowUp, and Enter to toggle selection', () => {
    const onSelectionChange = vi.fn()
    render(
      <SearchableList
        items={SAMPLE_ITEMS}
        debounceMs={0}
        onSelectionChange={onSelectionChange}
      />,
    )

    const rows = screen.getAllByRole('row')
    act(() => {
      rows[0].focus()
    })
    expect(document.activeElement).toBe(rows[0])

    fireEvent.keyDown(rows[0], { key: 'ArrowDown' })
    expect(document.activeElement).toBe(rows[1])

    fireEvent.keyDown(rows[1], { key: 'Enter' })
    expect(onSelectionChange).toHaveBeenCalledWith(['2'])
    expect(rows[1]).toHaveAttribute('aria-selected', 'true')

    fireEvent.keyDown(rows[1], { key: 'ArrowUp' })
    expect(document.activeElement).toBe(rows[0])

    fireEvent.keyDown(rows[1], { key: 'Enter' })
    expect(onSelectionChange).toHaveBeenLastCalledWith([])
  })

  it('renders select-all with indeterminate state and bulk actions toolbar when selected', () => {
    const onDeleteBulk = vi.fn()
    const bulkActions: SearchableListBulkAction<TestItem>[] = [
      { id: 'delete', label: 'Delete selected', variant: 'danger', onAction: onDeleteBulk },
    ]

    function ControlledWrapper() {
      const [selectedIds, setSelectedIds] = useState<string[]>(['1'])
      return (
        <SearchableList
          items={SAMPLE_ITEMS}
          selectedIds={selectedIds}
          onSelectionChange={setSelectedIds}
          bulkActions={bulkActions}
          showSelectAll
        />
      )
    }

    render(<ControlledWrapper />)

    const selectAll = screen.getByLabelText('Select all') as HTMLInputElement
    expect(selectAll.indeterminate).toBe(true)
    expect(selectAll).toHaveAttribute('aria-checked', 'mixed')

    const toolbar = screen.getByRole('toolbar', { name: 'Bulk actions' })
    expect(toolbar).toBeInTheDocument()
    expect(screen.getByText('1 selected')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Delete selected' }))
    expect(onDeleteBulk).toHaveBeenCalledWith([SAMPLE_ITEMS[0]], ['1'])

    // Click select all -> selects all 4
    fireEvent.click(selectAll)
    expect(selectAll.checked).toBe(true)
    expect(selectAll.indeterminate).toBe(false)
    expect(screen.getByText('4 selected')).toBeInTheDocument()

    // Click select all again -> clears all
    fireEvent.click(selectAll)
    expect(selectAll.checked).toBe(false)
    expect(screen.queryByRole('toolbar', { name: 'Bulk actions' })).not.toBeInTheDocument()
  })

  it('supports per-row action buttons, loadingIds state, and onRowClick isolation', () => {
    const onRowClick = vi.fn()
    const onEdit = vi.fn()
    const rowActions: SearchableListRowAction<TestItem>[] = [
      { id: 'edit', label: 'Edit', onAction: onEdit },
    ]

    render(
      <SearchableList
        items={SAMPLE_ITEMS.slice(0, 2)}
        loadingIds={['2']}
        rowActions={rowActions}
        onRowClick={onRowClick}
      />,
    )

    const editFirst = screen.getByRole('button', { name: 'Edit Architect' })
    const editSecond = screen.getByRole('button', { name: 'Edit Reviewer' })

    expect(editFirst).toBeEnabled()
    expect(editSecond).toBeDisabled()
    expect(editSecond).toHaveAttribute('aria-busy', 'true')

    fireEvent.click(editFirst)
    expect(onEdit).toHaveBeenCalledWith(SAMPLE_ITEMS[0])
    expect(onRowClick).not.toHaveBeenCalled()

    fireEvent.click(screen.getByText('Architect'))
    expect(onRowClick).toHaveBeenCalledWith(SAMPLE_ITEMS[0])
  })

  it('tracks loading state for async row actions until resolved', async () => {
    let resolveAction!: () => void
    const asyncAction = vi.fn(
      () =>
        new Promise<void>((resolve) => {
          resolveAction = resolve
        }),
    )

    render(
      <SearchableList
        items={[SAMPLE_ITEMS[0]]}
        rowActions={[{ id: 'delete', label: 'Delete', variant: 'danger', onAction: asyncAction }]}
      />,
    )

    const deleteButton = screen.getByRole('button', { name: 'Delete Architect' })
    fireEvent.click(deleteButton)

    expect(deleteButton).toBeDisabled()
    expect(deleteButton).toHaveAttribute('aria-busy', 'true')

    await act(async () => {
      resolveAction()
    })

    expect(deleteButton).toBeEnabled()
    expect(deleteButton).not.toHaveAttribute('aria-busy')
  })

  it('renders custom renderRow, loading state, and empty state with action button', () => {
    const onEmptyAction = vi.fn()
    const { rerender } = render(
      <SearchableList
        items={[]}
        isLoading
        emptyMessage="Nothing here"
        emptyActionLabel="Add item"
        onEmptyAction={onEmptyAction}
      />,
    )

    expect(screen.getByRole('status', { name: 'Loading items' })).toBeInTheDocument()

    rerender(
      <SearchableList
        items={[]}
        isLoading={false}
        emptyMessage="Nothing here"
        emptyActionLabel="Add item"
        onEmptyAction={onEmptyAction}
      />,
    )

    expect(screen.getByText('Nothing here')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Add item' }))
    expect(onEmptyAction).toHaveBeenCalledTimes(1)

    rerender(
      <SearchableList
        items={[SAMPLE_ITEMS[0]]}
        renderRow={(item) => <span data-testid="custom-row">{`Custom: ${item.name}`}</span>}
      />,
    )

    expect(screen.getByTestId('custom-row')).toHaveTextContent('Custom: Architect')
  })
})
