import {
  useEffect,
  useId,
  useRef,
  useState,
  type KeyboardEvent,
  type MouseEvent,
  type ReactNode,
} from 'react'
import {
  Check,
  ChevronDown,
  ChevronUp,
  Edit3,
  Search,
  Trash2,
} from 'lucide-react'

/** Supported status badge values for items in {@link SearchableList}. */
export type SearchableListStatus = 'active' | 'inactive' | 'error' | 'pending'

/** Minimum shape required for items rendered by {@link SearchableList}. */
export interface SearchableListItem {
  id: string
  label?: string
  name?: string
  title?: string
  description?: string
  status?: SearchableListStatus
  searchText?: string
}

/** Contextual state passed to a custom `renderRow` renderer. */
export interface SearchableListRowContext {
  isSelected: boolean
  isFocused: boolean
  isLoading: boolean
}

/** Action button shown in the bulk selection toolbar when one or more items are selected. */
export interface SearchableListBulkAction<T extends SearchableListItem> {
  id: string
  label: string
  icon?: ReactNode
  variant?: 'default' | 'primary' | 'danger'
  disabled?: boolean
  onAction: (selectedItems: T[], selectedIds: string[]) => void | Promise<void>
}

/** Per-row action button displayed at the trailing edge of each row. */
export interface SearchableListRowAction<T extends SearchableListItem> {
  id: string
  label: string
  icon?: ReactNode
  variant?: 'default' | 'primary' | 'danger'
  disabled?: boolean | ((item: T) => boolean)
  hidden?: boolean | ((item: T) => boolean)
  loading?: boolean | ((item: T) => boolean)
  onAction: (item: T) => void | Promise<void>
}

/** Props for the generic {@link SearchableList} component. */
export interface SearchableListProps<T extends SearchableListItem> {
  items: readonly T[]
  searchLabel?: string
  searchPlaceholder?: string
  debounceMs?: number
  loadingIds?: ReadonlySet<string> | readonly string[]
  selectedIds?: ReadonlySet<string> | readonly string[]
  onSelectionChange?: (selectedIds: string[]) => void
  bulkActions?: readonly SearchableListBulkAction<T>[]
  rowActions?: readonly SearchableListRowAction<T>[]
  renderRow?: (item: T, context: SearchableListRowContext) => ReactNode
  onRowClick?: (item: T) => void
  showSelectAll?: boolean
  emptyMessage?: string
  emptyActionLabel?: string
  onEmptyAction?: () => void
  isLoading?: boolean
  ariaLabel?: string
  className?: string
  getItemId?: (item: T) => string
  filterItem?: (item: T, query: string) => boolean
}

const STATUS_BADGE_MAP: Record<
  SearchableListStatus,
  { label: string; badgeClass: string; dotClass: string }
> = {
  active: {
    label: 'Active',
    badgeClass: 'border-emerald-500/30 bg-emerald-50 text-emerald-700',
    dotClass: 'bg-emerald-600',
  },
  inactive: {
    label: 'Inactive',
    badgeClass: 'border-[var(--maf-line)] bg-slate-100 text-slate-600',
    dotClass: 'bg-slate-400',
  },
  error: {
    label: 'Error',
    badgeClass: 'border-rose-500/30 bg-rose-50 text-rose-700',
    dotClass: 'bg-rose-600',
  },
  pending: {
    label: 'Pending',
    badgeClass: 'border-amber-500/30 bg-amber-50 text-amber-800',
    dotClass: 'bg-amber-600 animate-pulse',
  },
}

const ACTION_BUTTON_VARIANTS: Record<'default' | 'primary' | 'danger', string> = {
  default:
    'border border-[var(--maf-line)] bg-[var(--maf-surface)] text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)]',
  primary:
    'border border-transparent bg-indigo-600 text-[var(--maf-on-brand)] hover:bg-indigo-700',
  danger:
    'border border-rose-500/30 bg-rose-50 text-rose-700 hover:bg-rose-100',
}

function isValidStatus(value: unknown): value is SearchableListStatus {
  return value === 'active' || value === 'inactive' || value === 'error' || value === 'pending'
}

function toIdSet(value?: ReadonlySet<string> | readonly string[]): Set<string> {
  if (!value) return new Set()
  return value instanceof Set ? new Set(value) : new Set(value)
}

function defaultFilterItem<T extends SearchableListItem>(item: T, normalizedQuery: string): boolean {
  if (typeof item.searchText === 'string') {
    return item.searchText.toLowerCase().includes(normalizedQuery)
  }

  for (const val of Object.values(item as Record<string, unknown>)) {
    if (typeof val === 'string' && val.toLowerCase().includes(normalizedQuery)) {
      return true
    }
    if (typeof val === 'number' && String(val).toLowerCase().includes(normalizedQuery)) {
      return true
    }
  }
  return false
}

function resolveFlag<T>(flag: boolean | ((item: T) => boolean) | undefined, item: T): boolean {
  if (typeof flag === 'function') return flag(item)
  return Boolean(flag)
}

function resolveDefaultActionIcon(id: string, variant?: 'default' | 'primary' | 'danger'): ReactNode {
  const normalizedId = id.toLowerCase()
  if (variant === 'danger' || normalizedId.includes('delete') || normalizedId.includes('remove')) {
    return <Trash2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
  }
  if (normalizedId.includes('edit') || normalizedId.includes('rename')) {
    return <Edit3 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
  }
  if (
    normalizedId.includes('confirm') ||
    normalizedId.includes('approve') ||
    normalizedId.includes('activate') ||
    normalizedId.includes('complete')
  ) {
    return <Check className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
  }
  return null
}

function LoadingSpinner({ label }: { label?: string }) {
  return (
    <span
      className="inline-block h-3.5 w-3.5 shrink-0 animate-spin rounded-full border-2 border-current border-t-transparent"
      aria-hidden={label ? undefined : true}
      aria-label={label}
    />
  )
}

function StatusBadge({ status }: { status: SearchableListStatus }) {
  const config = STATUS_BADGE_MAP[status]
  return (
    <span
      className={`inline-flex shrink-0 items-center gap-1.5 rounded-full border px-2 py-0.5 text-xs font-medium ${config.badgeClass}`}
    >
      {status === 'active' ? (
        <Check className="h-3 w-3 shrink-0" aria-hidden="true" />
      ) : (
        <span className={`h-1.5 w-1.5 rounded-full ${config.dotClass}`} aria-hidden="true" />
      )}
      <span>{config.label}</span>
    </span>
  )
}

function isInteractiveTarget(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false
  return Boolean(target.closest('button, a, input, select, textarea, [role="button"]'))
}

function isPromiseLike(value: unknown): value is PromiseLike<unknown> {
  return (
    typeof value === 'object' &&
    value !== null &&
    'then' in value &&
    typeof (value as { then?: unknown }).then === 'function'
  )
}

/**
 * Accessible, generic searchable list with debounced filtering, keyboard navigation,
 * single/bulk selection with indeterminate select-all, status badges, and async action states.
 */
export function SearchableList<T extends SearchableListItem>({
  items,
  searchLabel = 'Search items',
  searchPlaceholder = 'Search...',
  debounceMs = 300,
  loadingIds,
  selectedIds,
  onSelectionChange,
  bulkActions,
  rowActions,
  renderRow,
  onRowClick,
  showSelectAll = true,
  emptyMessage = 'No items found',
  emptyActionLabel,
  onEmptyAction,
  isLoading = false,
  ariaLabel = 'Searchable list',
  className = '',
  getItemId,
  filterItem,
}: SearchableListProps<T>) {
  const instanceId = useId()
  const searchInputId = `${instanceId}-search`
  const listId = `${instanceId}-grid`

  const [searchInput, setSearchInput] = useState('')
  const [debouncedQuery, setDebouncedQuery] = useState('')
  const [uncontrolledSelected, setUncontrolledSelected] = useState<string[]>([])
  const [focusedIndex, setFocusedIndex] = useState<number>(-1)
  const [pendingRowActions, setPendingRowActions] = useState<Record<string, boolean>>({})
  const [pendingBulkActionId, setPendingBulkActionId] = useState<string | null>(null)

  const searchInputRef = useRef<HTMLInputElement>(null)
  const selectAllRef = useRef<HTMLInputElement>(null)
  const rowRefs = useRef<Map<string, HTMLDivElement>>(new Map())

  useEffect(() => {
    if (debounceMs <= 0) return
    const timer = window.setTimeout(() => {
      setDebouncedQuery(searchInput)
    }, debounceMs)
    return () => window.clearTimeout(timer)
  }, [searchInput, debounceMs])

  const activeQuery = debounceMs <= 0 ? searchInput : debouncedQuery
  const normalizedQuery = activeQuery.trim().toLowerCase()

  const resolveId = (item: T): string => (getItemId ? getItemId(item) : item.id)

  const filteredItems =
    normalizedQuery === ''
      ? items
      : items.filter((item) =>
          filterItem ? filterItem(item, activeQuery) : defaultFilterItem(item, normalizedQuery),
        )

  const isControlledSelection = selectedIds !== undefined
  const selectedSet = isControlledSelection
    ? toIdSet(selectedIds)
    : new Set(uncontrolledSelected)
  const loadingSet = toIdSet(loadingIds)

  const visibleIds = filteredItems.map(resolveId)
  const selectedVisibleCount = visibleIds.filter((id) => selectedSet.has(id)).length
  const allVisibleSelected =
    filteredItems.length > 0 && selectedVisibleCount === filteredItems.length
  const isIndeterminate =
    selectedVisibleCount > 0 && selectedVisibleCount < filteredItems.length

  useEffect(() => {
    if (selectAllRef.current) {
      selectAllRef.current.indeterminate = isIndeterminate
    }
  }, [isIndeterminate])

  const rovingIndex =
    filteredItems.length === 0
      ? -1
      : focusedIndex < 0
        ? 0
        : Math.min(focusedIndex, filteredItems.length - 1)

  const selectedItems = items.filter((item) => selectedSet.has(resolveId(item)))
  const selectedCount = selectedSet.size
  const hasSelectionSupport =
    showSelectAll ||
    selectedIds !== undefined ||
    onSelectionChange !== undefined ||
    (bulkActions !== undefined && bulkActions.length > 0)

  function commitSelection(nextIds: string[]) {
    if (!isControlledSelection) {
      setUncontrolledSelected(nextIds)
    }
    onSelectionChange?.(nextIds)
  }

  function toggleItemSelection(id: string) {
    const next = new Set(selectedSet)
    if (next.has(id)) {
      next.delete(id)
    } else {
      next.add(id)
    }
    commitSelection(Array.from(next))
  }

  function handleSelectAllToggle() {
    if (filteredItems.length === 0) return
    const next = new Set(selectedSet)
    if (allVisibleSelected) {
      for (const id of visibleIds) {
        next.delete(id)
      }
    } else {
      for (const id of visibleIds) {
        next.add(id)
      }
    }
    commitSelection(Array.from(next))
  }

  function clearSearch() {
    setSearchInput('')
    setDebouncedQuery('')
  }

  function focusRowAtIndex(nextIndex: number) {
    if (filteredItems.length === 0) return
    const clamped = Math.max(0, Math.min(nextIndex, filteredItems.length - 1))
    setFocusedIndex(clamped)
    const targetId = resolveId(filteredItems[clamped])
    rowRefs.current.get(targetId)?.focus()
  }

  function handleContainerKeyDown(e: KeyboardEvent<HTMLElement>) {
    if (e.key === 'Escape' && (searchInput !== '' || debouncedQuery !== '')) {
      e.preventDefault()
      clearSearch()
    }
  }

  function handleSearchKeyDown(e: KeyboardEvent<HTMLInputElement>) {
    if (e.key === 'Escape') {
      if (searchInput !== '' || debouncedQuery !== '') {
        e.preventDefault()
        e.stopPropagation()
        clearSearch()
      }
      return
    }
    if (e.key === 'ArrowDown' && filteredItems.length > 0) {
      e.preventDefault()
      focusRowAtIndex(0)
    }
  }

  function handleRowKeyDown(e: KeyboardEvent<HTMLDivElement>, index: number, id: string) {
    if (e.key === 'ArrowDown') {
      e.preventDefault()
      focusRowAtIndex(index + 1)
      return
    }
    if (e.key === 'ArrowUp') {
      e.preventDefault()
      focusRowAtIndex(index - 1)
      return
    }
    if (e.key === 'Home') {
      e.preventDefault()
      focusRowAtIndex(0)
      return
    }
    if (e.key === 'End') {
      e.preventDefault()
      focusRowAtIndex(filteredItems.length - 1)
      return
    }
    if (e.key === 'Enter' && !isInteractiveTarget(e.target)) {
      e.preventDefault()
      toggleItemSelection(id)
    }
  }

  async function triggerRowAction(action: SearchableListRowAction<T>, item: T, id: string) {
    const result = action.onAction(item)
    if (!isPromiseLike(result)) return

    const key = `${id}:${action.id}`
    setPendingRowActions((prev) => ({ ...prev, [key]: true }))
    try {
      await result
    } finally {
      setPendingRowActions((prev) => {
        const next = { ...prev }
        delete next[key]
        return next
      })
    }
  }

  async function triggerBulkAction(action: SearchableListBulkAction<T>) {
    const result = action.onAction(selectedItems, Array.from(selectedSet))
    if (!isPromiseLike(result)) return

    setPendingBulkActionId(action.id)
    try {
      await result
    } finally {
      setPendingBulkActionId(null)
    }
  }

  function handleRowClick(e: MouseEvent<HTMLDivElement>, index: number, item: T) {
    if (isInteractiveTarget(e.target)) return
    setFocusedIndex(index)
    onRowClick?.(item)
  }

  const hasActionsColumn = Boolean(rowActions && rowActions.length > 0)

  return (
    <section
      aria-label={ariaLabel}
      aria-busy={isLoading || undefined}
      onKeyDown={handleContainerKeyDown}
      className={`overflow-hidden rounded-xl border border-[var(--maf-line)] bg-[var(--maf-surface)] text-[var(--maf-ink)] shadow-xs ${className}`.trim()}
    >
      {/* Search & navigation header */}
      <div className="flex flex-wrap items-center gap-2 border-b border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] p-3">
        <div className="relative min-w-0 flex-1">
          <label htmlFor={searchInputId} className="sr-only">
            {searchLabel}
          </label>
          <Search
            className="pointer-events-none absolute top-1/2 left-3 h-4 w-4 -translate-y-1/2 text-[var(--maf-ink-muted)]"
            aria-hidden="true"
          />
          <input
            ref={searchInputRef}
            id={searchInputId}
            type="search"
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            onKeyDown={handleSearchKeyDown}
            placeholder={searchPlaceholder}
            aria-label={searchLabel}
            aria-controls={listId}
            className="w-full rounded-lg border border-[var(--maf-control-line)] bg-[var(--maf-surface)] py-2 pr-16 pl-9 text-sm text-[var(--maf-ink)] placeholder:text-[var(--maf-ink-muted)] focus:border-[var(--maf-focus)] focus:outline-none"
          />
          {searchInput !== '' ? (
            <button
              type="button"
              onClick={() => {
                clearSearch()
                searchInputRef.current?.focus()
              }}
              aria-label="Clear search"
              className="absolute top-1/2 right-1.5 -translate-y-1/2 rounded-md px-2 py-1 text-xs font-medium text-[var(--maf-ink-muted)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)]"
            >
              Clear
            </button>
          ) : null}
        </div>

        <div className="flex shrink-0 items-center gap-1">
          <button
            type="button"
            onClick={() => focusRowAtIndex(rovingIndex <= 0 ? 0 : rovingIndex - 1)}
            disabled={isLoading || filteredItems.length === 0}
            aria-label="Previous item"
            className="inline-flex items-center justify-center rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface)] p-2 text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)] disabled:opacity-50"
          >
            <ChevronUp className="h-4 w-4" aria-hidden="true" />
          </button>
          <button
            type="button"
            onClick={() =>
              focusRowAtIndex(
                focusedIndex < 0 ? 0 : Math.min(rovingIndex + 1, filteredItems.length - 1),
              )
            }
            disabled={isLoading || filteredItems.length === 0}
            aria-label="Next item"
            className="inline-flex items-center justify-center rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface)] p-2 text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)] hover:text-[var(--maf-ink)] disabled:opacity-50"
          >
            <ChevronDown className="h-4 w-4" aria-hidden="true" />
          </button>
        </div>
      </div>

      {/* Bulk selection toolbar */}
      {selectedCount > 0 ? (
        <div
          role="toolbar"
          aria-label="Bulk actions"
          className="flex flex-wrap items-center justify-between gap-2 border-b border-[var(--maf-line)] bg-indigo-50 px-3 py-2 text-sm text-indigo-700"
        >
          <div className="flex items-center gap-3">
            <span aria-live="polite" className="font-medium">
              {selectedCount} selected
            </span>
            <button
              type="button"
              onClick={() => commitSelection([])}
              className="rounded-md px-2 py-1 text-xs font-medium underline-offset-2 hover:underline"
            >
              Clear selection
            </button>
          </div>

          {bulkActions && bulkActions.length > 0 ? (
            <div className="flex flex-wrap items-center gap-2">
              {bulkActions.map((action) => {
                const isActionPending = pendingBulkActionId === action.id
                const variantClass = ACTION_BUTTON_VARIANTS[action.variant ?? 'default']
                const icon = action.icon ?? resolveDefaultActionIcon(action.id, action.variant)

                return (
                  <button
                    key={action.id}
                    type="button"
                    disabled={Boolean(action.disabled) || pendingBulkActionId !== null}
                    aria-busy={isActionPending || undefined}
                    onClick={() => {
                      void triggerBulkAction(action)
                    }}
                    className={`inline-flex items-center justify-center gap-1.5 rounded-lg px-3 py-1.5 text-xs font-medium transition-colors disabled:opacity-50 ${variantClass}`}
                  >
                    {isActionPending ? <LoadingSpinner /> : icon}
                    <span>{action.label}</span>
                  </button>
                )
              })}
            </div>
          ) : null}
        </div>
      ) : null}

      {/* Select-all header row */}
      {showSelectAll ? (
        <div className="flex items-center justify-between gap-2 border-b border-[var(--maf-line)] bg-[var(--maf-surface)] px-3 py-2 text-xs text-[var(--maf-ink-muted)]">
          <label className="inline-flex cursor-pointer items-center gap-2 font-medium text-[var(--maf-ink-soft)]">
            <input
              ref={selectAllRef}
              type="checkbox"
              checked={allVisibleSelected}
              aria-checked={isIndeterminate ? 'mixed' : allVisibleSelected}
              disabled={isLoading || filteredItems.length === 0}
              onChange={handleSelectAllToggle}
              className="h-4 w-4 rounded border-[var(--maf-control-line)] text-indigo-600 focus:ring-indigo-500"
            />
            <span>Select all</span>
          </label>
          <span aria-live="polite">
            {filteredItems.length} {filteredItems.length === 1 ? 'item' : 'items'}
          </span>
        </div>
      ) : null}

      {/* Body: Loading / Empty / Rows */}
      {isLoading ? (
        <div
          id={listId}
          role="status"
          aria-live="polite"
          aria-label="Loading items"
          className="divide-y divide-[var(--maf-line)]"
        >
          <span className="sr-only">Loading items...</span>
          {[0, 1, 2].map((skeletonIndex) => (
            <div
              key={skeletonIndex}
              aria-hidden="true"
              className="flex items-center gap-3 px-3 py-3"
            >
              {hasSelectionSupport ? (
                <div className="h-4 w-4 animate-pulse rounded bg-[var(--maf-surface-subtle)]" />
              ) : null}
              <div className="flex-1 space-y-2">
                <div className="h-4 w-1/3 animate-pulse rounded bg-[var(--maf-surface-subtle)]" />
                <div className="h-3 w-2/3 animate-pulse rounded bg-[var(--maf-surface-subtle)]" />
              </div>
              <div className="h-6 w-16 animate-pulse rounded-full bg-[var(--maf-surface-subtle)]" />
            </div>
          ))}
        </div>
      ) : filteredItems.length === 0 ? (
        <div
          id={listId}
          role="status"
          aria-live="polite"
          className="flex flex-col items-center justify-center gap-3 px-4 py-10 text-center text-[var(--maf-ink-muted)]"
        >
          <Search className="h-6 w-6 opacity-60" aria-hidden="true" />
          <p className="text-sm font-medium text-[var(--maf-ink-soft)]">{emptyMessage}</p>
          <div className="flex flex-wrap items-center justify-center gap-2">
            {searchInput !== '' ? (
              <button
                type="button"
                onClick={() => {
                  clearSearch()
                  searchInputRef.current?.focus()
                }}
                className="inline-flex items-center justify-center rounded-lg border border-[var(--maf-line)] bg-[var(--maf-surface)] px-3 py-1.5 text-sm font-medium text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-subtle)]"
              >
                Clear search
              </button>
            ) : null}
            {emptyActionLabel && onEmptyAction ? (
              <button
                type="button"
                onClick={onEmptyAction}
                className="inline-flex items-center justify-center rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-[var(--maf-on-brand)] shadow-xs hover:bg-indigo-700"
              >
                {emptyActionLabel}
              </button>
            ) : null}
          </div>
        </div>
      ) : (
        <div
          id={listId}
          role="grid"
          aria-label={ariaLabel}
          aria-multiselectable="true"
          aria-rowcount={filteredItems.length}
          className="divide-y divide-[var(--maf-line)]"
        >
          {filteredItems.map((item, index) => {
            const id = resolveId(item)
            const isSelected = selectedSet.has(id)
            const isFocused = rovingIndex === index
            const isRowLoading = loadingSet.has(id)
            const itemLabel = item.label ?? item.name ?? item.title ?? id
            const itemStatus = isValidStatus(item.status) ? item.status : undefined
            const visibleRowActions = rowActions?.filter(
              (action) => !resolveFlag(action.hidden, item),
            )

            return (
              <div
                key={id}
                ref={(el) => {
                  if (el) {
                    rowRefs.current.set(id, el)
                  } else {
                    rowRefs.current.delete(id)
                  }
                }}
                role="row"
                aria-rowindex={index + 1}
                aria-selected={isSelected}
                aria-busy={isRowLoading || undefined}
                tabIndex={isFocused ? 0 : -1}
                onFocus={() => setFocusedIndex(index)}
                onKeyDown={(e) => handleRowKeyDown(e, index, id)}
                onClick={(e) => handleRowClick(e, index, item)}
                className={`flex flex-wrap items-center gap-3 px-3 py-2.5 transition-colors focus:outline-none ${
                  isSelected ? 'bg-indigo-50/70' : ''
                } ${onRowClick ? 'cursor-pointer hover:bg-[var(--maf-surface-subtle)]' : ''} ${
                  focusedIndex === index ? 'ring-2 ring-inset ring-[var(--maf-focus)]' : ''
                }`.trim()}
              >
                {hasSelectionSupport ? (
                  <div role="gridcell" className="flex shrink-0 items-center">
                    <input
                      type="checkbox"
                      checked={isSelected}
                      disabled={isRowLoading}
                      aria-label={`Select ${itemLabel}`}
                      onClick={(e) => e.stopPropagation()}
                      onChange={() => toggleItemSelection(id)}
                      className="h-4 w-4 rounded border-[var(--maf-control-line)] text-indigo-600 focus:ring-indigo-500"
                    />
                  </div>
                ) : null}

                <div role="gridcell" className="min-w-[12rem] flex-1">
                  {renderRow ? (
                    renderRow(item, {
                      isSelected,
                      isFocused: focusedIndex === index,
                      isLoading: isRowLoading,
                    })
                  ) : (
                    <div className="min-w-0">
                      <div className="truncate text-sm font-medium text-[var(--maf-ink)]">
                        {itemLabel}
                      </div>
                      {item.description ? (
                        <div className="truncate text-xs text-[var(--maf-ink-muted)]">
                          {item.description}
                        </div>
                      ) : null}
                    </div>
                  )}
                </div>

                {itemStatus ? (
                  <div role="gridcell" className="flex shrink-0 items-center">
                    <StatusBadge status={itemStatus} />
                  </div>
                ) : null}

                {hasActionsColumn && visibleRowActions && visibleRowActions.length > 0 ? (
                  <div
                    role="gridcell"
                    className="flex shrink-0 flex-wrap items-center gap-1.5"
                  >
                    {visibleRowActions.map((action) => {
                      const actionKey = `${id}:${action.id}`
                      const isActionPending =
                        Boolean(pendingRowActions[actionKey]) ||
                        resolveFlag(action.loading, item)
                      const isActionLoading = isRowLoading || isActionPending
                      const isActionDisabled =
                        isActionLoading || resolveFlag(action.disabled, item)
                      const variantClass = ACTION_BUTTON_VARIANTS[action.variant ?? 'default']
                      const icon =
                        action.icon ?? resolveDefaultActionIcon(action.id, action.variant)

                      return (
                        <button
                          key={action.id}
                          type="button"
                          disabled={isActionDisabled}
                          aria-busy={isActionLoading || undefined}
                          aria-label={`${action.label} ${itemLabel}`}
                          onClick={(e) => {
                            e.stopPropagation()
                            void triggerRowAction(action, item, id)
                          }}
                          className={`inline-flex items-center justify-center gap-1.5 rounded-lg px-2.5 py-1.5 text-xs font-medium transition-colors disabled:opacity-50 ${variantClass}`}
                        >
                          {isActionLoading ? <LoadingSpinner /> : icon}
                          <span>{action.label}</span>
                        </button>
                      )
                    })}
                  </div>
                ) : null}
              </div>
            )
          })}
        </div>
      )}
    </section>
  )
}

export default SearchableList
