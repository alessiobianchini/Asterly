import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { ArrowLeft, ChevronDown, ChevronRight, FileText, Folder, Plus, Search, Save, Trash2, WandSparkles } from 'lucide-react'
import {
  createWikiPage,
  deleteWikiPage,
  fetchWikiBacklinks,
  fetchWikiPage,
  fetchWikiWorkspace,
  renameWikiPage,
  searchWikiPages,
  suggestWikiPages,
  updateWikiPage,
} from '../api/client'
import { MarkdownContent } from '../components/MarkdownContent'
import { useConfirm, type ConfirmOptions } from '../components/ui/ConfirmDialog/ConfirmDialog'
import { useDocumentTitle } from '../hooks/useDocumentTitle'
import type { WikiPage, WikiPageSummary } from '../types/api'

interface TreeNode {
  name: string
  id: string
  path?: string
  children: Map<string, TreeNode>
}

function buildTree(pages: WikiPageSummary[]): TreeNode[] {
  const root = new Map<string, TreeNode>()
  for (const page of pages) {
    const segments = page.path.replace(/\.md$/i, '').split('/')
    let children = root
    for (const [index, segment] of segments.entries()) {
      const id = segments.slice(0, index + 1).join('/')
      let node = children.get(segment)
      if (!node) {
        node = { id, name: segment, children: new Map() }
        children.set(segment, node)
      }
      if (index === segments.length - 1) node.path = page.path
      children = node.children
    }
  }
  return [...root.values()].sort((a, b) => a.name.localeCompare(b.name))
}

function toPagePath(value: string): string {
  const path = value.trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '')
  return path.toLowerCase().endsWith('.md') ? path : `${path}.md`
}

function slugFromTitle(value: string): string {
  const path = value.trim().replace(/\\/g, '/').split('/').map((part) =>
    part.toLowerCase().trim().replace(/\s+/g, '-').replace(/[<>:"|?*]/g, ''),
  ).filter(Boolean).join('/')
  return path || 'untitled'
}

function linkMatchesPage(target: string, page: WikiPageSummary): boolean {
  const normalized = target.replace(/\\/g, '/').replace(/\.md$/i, '').toLowerCase()
  return normalized === page.title.toLowerCase() ||
    normalized === page.path.replace(/\.md$/i, '').toLowerCase()
}

function TreeItems({
  nodes,
  selectedPath,
  expanded,
  onToggle,
  onSelect,
}: {
  nodes: TreeNode[]
  selectedPath: string | null
  expanded: Set<string>
  onToggle: (key: string) => void
  onSelect: (path: string) => void
}) {
  return (
    <ul className="space-y-0.5">
      {nodes.map((node) => {
        const key = node.path ?? `folder:${node.id}`
        const hasChildren = node.children.size > 0
        const isOpen = expanded.has(key)
        return (
          <li key={key}>
            {node.path ? (
              <div className="flex items-center">
                {hasChildren ? (
                  <button type="button" onClick={() => onToggle(key)} aria-expanded={isOpen}
                    aria-label={`${isOpen ? 'Collapse' : 'Expand'} ${node.name}`}
                    className="rounded p-1 text-slate-400 hover:bg-white">
                    {isOpen ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
                  </button>
                ) : <span className="w-5 shrink-0" />}
                <button
                  type="button"
                  onClick={() => onSelect(node.path!)}
                  aria-current={selectedPath === node.path ? 'page' : undefined}
                  className={`flex min-w-0 flex-1 items-center gap-2 rounded-md px-2 py-1.5 text-left text-sm ${
                    selectedPath === node.path
                      ? 'bg-indigo-50 font-semibold text-indigo-700'
                      : 'text-slate-700 hover:bg-slate-100'
                  }`}
                >
                  <FileText className="h-4 w-4 shrink-0 text-slate-400" />
                  <span className="truncate">{node.name}</span>
                </button>
              </div>
            ) : (
              <button
                type="button"
                onClick={() => onToggle(key)}
                aria-expanded={isOpen}
                className="flex w-full items-center gap-1.5 rounded-md px-1.5 py-1.5 text-left text-xs font-semibold text-slate-500 hover:bg-slate-100"
              >
                {isOpen ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
                <Folder className="h-3.5 w-3.5" />
                <span className="truncate">{node.name}</span>
              </button>
            )}
            {hasChildren && isOpen && (
              <div className="ml-3 border-l border-slate-200 pl-1.5">
                <TreeItems
                  nodes={[...node.children.values()].sort((a, b) => a.name.localeCompare(b.name))}
                  selectedPath={selectedPath}
                  expanded={expanded}
                  onToggle={onToggle}
                  onSelect={onSelect}
                />
              </div>
            )}
          </li>
        )
      })}
    </ul>
  )
}

/** Three ways to lose an unsaved wiki draft (switch page, new page, Cancel) all ask the same question. */
const DISCARD_DRAFT: ConfirmOptions = {
  title: 'Discard your unsaved wiki changes?',
  message: 'What you typed in this page is lost; the saved version stays.',
  confirmLabel: 'Discard changes',
}

export function WikiPageView() {
  const [searchParams, setSearchParams] = useSearchParams()
  const navigate = useNavigate()
  const confirm = useConfirm()
  const selectedPath = searchParams.get('page')
  const [pages, setPages] = useState<WikiPageSummary[]>([])
  const [recent, setRecent] = useState<WikiPageSummary[]>([])
  const [page, setPage] = useState<WikiPage | null>(null)
  useDocumentTitle(page ? `${page.title} – Wiki` : 'Wiki')
  const [backlinks, setBacklinks] = useState<WikiPageSummary[]>([])
  const [isEditing, setIsEditing] = useState(false)
  const [draftTitle, setDraftTitle] = useState('')
  const [draftPath, setDraftPath] = useState('')
  const [draftContent, setDraftContent] = useState('')
  const [search, setSearch] = useState('')
  const [searchResults, setSearchResults] = useState<WikiPageSummary[]>([])
  const [linkSuggestions, setLinkSuggestions] = useState<WikiPageSummary[]>([])
  const [expandedFolders, setExpandedFolders] = useState<Set<string>>(new Set())
  const [quickOpen, setQuickOpen] = useState(false)
  const [searchedQuery, setSearchedQuery] = useState('')
  const [sidebarOpen, setSidebarOpen] = useState(false)
  const [quickQuery, setQuickQuery] = useState('')
  const [quickIndex, setQuickIndex] = useState(0)
  const [pageError, setPageError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [isSaving, setIsSaving] = useState(false)
  const editorRef = useRef<HTMLTextAreaElement | null>(null)
  const quickInputRef = useRef<HTMLInputElement | null>(null)
  const autocompleteMatch = draftContent.match(/\[\[([^\]\n|]*)(?:\|([^\]\n]*))?$/)
  const autocompleteQuery = autocompleteMatch?.[1] ?? null
  const tree = useMemo(() => buildTree(pages), [pages])

  const refreshWorkspace = useCallback(async () => {
    const workspace = await fetchWikiWorkspace()
    setPages(workspace.pages)
    setRecent(workspace.recent)
  }, [])

  useEffect(() => {
    let cancelled = false
    fetchWikiWorkspace()
      .then((workspace) => {
        if (cancelled) return
        setPages(workspace.pages)
        setRecent(workspace.recent)
      })
      .catch((error: unknown) => {
        if (!cancelled) setPageError(error instanceof Error ? error.message : 'Failed to load wiki pages.')
      })
    return () => { cancelled = true }
  }, [])

  useEffect(() => {
    if (!selectedPath) {
      return
    }
    let cancelled = false
    Promise.all([fetchWikiPage(selectedPath), fetchWikiBacklinks(selectedPath)])
      .then(([loadedPage, loadedBacklinks]) => {
        if (cancelled) return
        setPage(loadedPage)
        setBacklinks(loadedBacklinks)
        void refreshWorkspace()
      })
      .catch((error: unknown) => {
        if (!cancelled) {
          setPageError(error instanceof Error ? error.message : 'Failed to load wiki page.')
          setPage(null)
        }
      })
    return () => { cancelled = true }
  }, [selectedPath, refreshWorkspace])

  useEffect(() => {
    if (!search.trim()) {
      return
    }
    let cancelled = false
    const timer = window.setTimeout(() => {
      searchWikiPages(search)
        .then((results) => { if (!cancelled) { setSearchResults(results); setSearchedQuery(search) } })
        .catch((error: unknown) => {
          if (!cancelled) setPageError(error instanceof Error ? error.message : 'Wiki search failed.')
        })
    }, 150)
    return () => {
      cancelled = true
      window.clearTimeout(timer)
    }
  }, [search])

  useEffect(() => {
    if (autocompleteQuery === null) {
      return
    }
    let cancelled = false
    suggestWikiPages(autocompleteQuery)
      .then((suggestions) => { if (!cancelled) setLinkSuggestions(suggestions) })
      .catch((error: unknown) => {
        if (!cancelled) setPageError(error instanceof Error ? error.message : 'Wiki link suggestions failed.')
      })
    return () => { cancelled = true }
  }, [autocompleteQuery])

  useEffect(() => {
    function handleShortcut(event: globalThis.KeyboardEvent) {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'p') {
        event.preventDefault()
        setQuickOpen(true)
      }
    }
    window.addEventListener('keydown', handleShortcut)
    return () => window.removeEventListener('keydown', handleShortcut)
  }, [])

  useEffect(() => {
    if (!quickOpen) return
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    quickInputRef.current?.focus()
    function closeOnEscape(event: globalThis.KeyboardEvent) {
      if (event.key === 'Escape') setQuickOpen(false)
    }
    document.addEventListener('keydown', closeOnEscape)
    return () => {
      document.removeEventListener('keydown', closeOnEscape)
      opener?.focus()
    }
  }, [quickOpen])

  const quickResults = useMemo(() => {
    const query = quickQuery.trim().toLowerCase()
    return pages
      .filter((item) => !query || item.title.toLowerCase().includes(query) || item.path.toLowerCase().includes(query))
      .slice(0, 12)
  }, [pages, quickQuery])

  async function choosePath(path: string) {
    setSidebarOpen(false)
    const hasUnsavedChanges = isEditing && (
      page
        ? draftTitle !== page.title || draftContent !== page.content || draftPath !== page.path.replace(/\.md$/i, '')
        : draftTitle.trim().length > 0 || draftContent.length > 0
    )
    if (hasUnsavedChanges && !(await confirm(DISCARD_DRAFT))) return
    setIsEditing(false)
    setPage(null)
    setBacklinks([])
    setPageError(null)
    setNotice(null)
    const next = new URLSearchParams(searchParams)
    next.set('page', path)
    setSearchParams(next)
  }

  const hasUnsavedDraft = isEditing && (
    page
      ? draftTitle !== page.title || draftContent !== page.content || draftPath !== page.path.replace(/\.md$/i, '')
      : draftTitle.trim().length > 0 || draftContent.length > 0
  )

  useEffect(() => {
    if (!hasUnsavedDraft) return
    function warnBeforeUnload(event: BeforeUnloadEvent) {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', warnBeforeUnload)
    return () => window.removeEventListener('beforeunload', warnBeforeUnload)
  }, [hasUnsavedDraft])

  function confirmLeave(event: { preventDefault: () => void }) {
    if (!hasUnsavedDraft) return
    // The click must be held open across the dialog, so the navigation is replayed
    // instead of prevented: preventDefault here would cancel the link for good.
    // The target is hardcoded to '/' because the only links that use it (:484, :571)
    // both point there; a third link to another route must pass its own `to`.
    event.preventDefault()
    void confirm(DISCARD_DRAFT).then((discard) => {
      if (discard) navigate('/')
    })
  }

  async function startNewPage(title = '') {
    if (isEditing && (draftTitle.trim() || draftContent) && !(await confirm(DISCARD_DRAFT))) return
    setPage(null)
    setIsEditing(true)
    setDraftTitle(title)
    setDraftPath(slugFromTitle(title))
    setDraftContent('')
    setPageError(null)
    setNotice(null)
    const next = new URLSearchParams(searchParams)
    next.delete('page')
    setSearchParams(next)
    window.setTimeout(() => editorRef.current?.focus(), 0)
  }

  function startEditing() {
    if (!page) return
    setDraftTitle(page.title)
    setDraftPath(page.path.replace(/\.md$/i, ''))
    setDraftContent(page.content)
    setIsEditing(true)
    setPageError(null)
  }

  function selectWikiTarget(target: string) {
    const match = pages.find((item) => linkMatchesPage(target, item))
    if (match) {
      void choosePath(match.path)
    } else {
      void startNewPage(target)
    }
  }

  function insertWikiSuggestion(title: string) {
    const match = draftContent.match(/\[\[([^\]\n|]*)(?:\|([^\]\n]*))?$/)
    if (!match) return
    const alias = match[2]
    const replacement = `[[${title}${alias === undefined ? '' : `|${alias}`}]]`
    setDraftContent((current) => current.replace(/\[\[([^\]\n|]*)(?:\|([^\]\n]*))?$/, replacement))
    setLinkSuggestions([])
    window.setTimeout(() => editorRef.current?.focus(), 0)
  }

  async function savePage() {
    setPageError(null)
    setNotice(null)
    setIsSaving(true)
    try {
      if (!draftTitle.trim() || !draftPath.trim()) {
        throw new Error('Both a page title and path are required.')
      }
      if (!page) {
        const created = await createWikiPage({
          path: toPagePath(draftPath),
          title: draftTitle.trim(),
          content: draftContent,
        })
        setIsEditing(false)
        await refreshWorkspace()
        const next = new URLSearchParams(searchParams)
        next.set('page', created.path)
        setSearchParams(next)
        setNotice(`Created “${created.title}”.`)
        return
      }

      let targetPath = page.path
      const requestedPath = toPagePath(draftPath)
      if (
        requestedPath.toLowerCase() !== page.path.toLowerCase() ||
        draftTitle.trim() !== page.title
      ) {
        const moved = await renameWikiPage(page.path, requestedPath, draftTitle.trim())
        targetPath = moved.page.path
        setPage(moved.page)
        const next = new URLSearchParams(searchParams)
        next.set('page', targetPath)
        setSearchParams(next)
      }
      const saved = await updateWikiPage(targetPath, {
        title: draftTitle.trim(),
        content: draftContent,
      })
      setPage(saved)
      setIsEditing(false)
      await refreshWorkspace()
      setNotice('Wiki page saved.')
    } catch (error: unknown) {
      setPageError(error instanceof Error ? error.message : 'Failed to save wiki page.')
    } finally {
      setIsSaving(false)
    }
  }

  async function deletePage() {
    if (!page) return
    setPageError(null)
    try {
      const references = await fetchWikiBacklinks(page.path)
      const confirmed = await confirm({
        title: `Delete “${page.title}”?`,
        message: references.length
          ? `Links from ${references.length} other page(s) will stop working.`
          : 'The page is removed from the workspace.',
        details: references.map((item) => `Linked from ${item.title}`),
        confirmLabel: 'Delete page',
      })
      if (!confirmed) return

      const result = await deleteWikiPage(page.path)
      setIsEditing(false)
      setPage(null)
      setBacklinks([])
      setSearchParams({})
      await refreshWorkspace()
      setNotice(result.orphanedBacklinks.length
        ? `Deleted page. Broken links remain in: ${result.orphanedBacklinks.map((item) => item.title).join(', ')}.`
        : 'Wiki page deleted.')
    } catch (error: unknown) {
      setPageError(error instanceof Error ? error.message : 'Failed to delete wiki page.')
    }
  }

  function handleEditorKeyDown(event: KeyboardEvent<HTMLTextAreaElement>) {
    if (autocompleteQuery !== null && linkSuggestions.length > 0 && (event.key === 'Enter' || event.key === 'Tab')) {
      event.preventDefault()
      insertWikiSuggestion(linkSuggestions[0].title)
    }
  }

  function handleQuickKeyDown(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key === 'Tab') {
      event.preventDefault() // the input is the only tab stop: results are reached with the arrow keys
    } else if (event.key === 'ArrowDown' && quickResults.length > 0) {
      event.preventDefault()
      setQuickIndex((index) => (index + 1) % quickResults.length)
    } else if (event.key === 'ArrowUp' && quickResults.length > 0) {
      event.preventDefault()
      setQuickIndex((index) => (index - 1 + quickResults.length) % quickResults.length)
    } else if (event.key === 'Enter' && quickResults[quickIndex]) {
      choosePath(quickResults[quickIndex].path)
      setQuickOpen(false)
      setQuickQuery('')
    }
  }

  function toggleFolder(key: string) {
    setExpandedFolders((current) => {
      const next = new Set(current)
      if (next.has(key)) next.delete(key)
      else next.add(key)
      return next
    })
  }

  return (
    <div className="flex h-screen bg-white text-slate-900">
      <aside className={`${sidebarOpen ? 'fixed inset-y-0 left-0 z-20 flex shadow-xl' : 'hidden'} w-72 shrink-0 flex-col border-r border-slate-200 bg-slate-50 md:static md:z-auto md:flex md:shadow-none`}>
        <div className="flex items-center justify-between border-b border-slate-200 px-4 py-3">
          <Link to="/" onClick={confirmLeave} className="inline-flex items-center gap-2 text-sm font-semibold text-slate-800 hover:text-indigo-700">
            <ArrowLeft className="h-4 w-4" />
            Wiki
          </Link>
          <button
            type="button"
            onClick={() => startNewPage()}
            aria-label="Create wiki page"
            title="Create page"
            className="rounded-md p-1.5 text-slate-600 hover:bg-white hover:text-indigo-700"
          >
            <Plus className="h-4 w-4" />
          </button>
        </div>

        <div className="space-y-3 overflow-y-auto p-3">
          <label className="relative block">
            <Search className="pointer-events-none absolute left-2.5 top-2.5 h-4 w-4 text-slate-400" />
            <input
              value={search}
              onChange={(event) => {
                setSearch(event.target.value)
                setSearchResults([])
              }}
              placeholder="Search wiki..."
              aria-label="Search wiki"
              className="w-full rounded-lg border border-slate-200 bg-white py-2 pl-8 pr-3 text-sm focus:border-indigo-500 focus:outline-none"
            />
          </label>
          {search.trim() && (
            <section aria-label="Search results">
              <h2 className="mb-1 px-2 text-caption font-semibold uppercase tracking-wide text-slate-400">Search results</h2>
              {searchResults.map((item) => (
                <button key={item.path} type="button" onClick={() => choosePath(item.path)}
                  className="block w-full truncate rounded-md px-2 py-1.5 text-left text-sm text-slate-700 hover:bg-white">
                  {item.title}<span className="ml-2 text-xs text-slate-400">{item.path}</span>
                </button>
              ))}
              {searchedQuery !== search && <p role="status" className="px-2 py-2 text-xs text-slate-400">Searching...</p>}
              {searchedQuery === search && searchResults.length === 0 && <p className="px-2 py-2 text-xs text-slate-400">No matches.</p>}
            </section>
          )}

          {recent.length > 0 && (
            <section aria-label="Recent pages">
              <h2 className="mb-1 px-2 text-caption font-semibold uppercase tracking-wide text-slate-400">Recent</h2>
              {recent.map((item) => (
                <button key={item.path} type="button" onClick={() => choosePath(item.path)}
                  className="block w-full truncate rounded-md px-2 py-1.5 text-left text-sm text-slate-700 hover:bg-white">
                  {item.title}
                </button>
              ))}
            </section>
          )}

          <section aria-label="Wiki page tree">
            <h2 className="mb-1 px-2 text-caption font-semibold uppercase tracking-wide text-slate-400">Pages</h2>
            {tree.length ? (
              <TreeItems
                nodes={tree}
                selectedPath={selectedPath}
                expanded={expandedFolders}
                onToggle={toggleFolder}
                onSelect={choosePath}
              />
            ) : (
              <p className="px-2 py-2 text-xs text-slate-400">No wiki pages yet.</p>
            )}
          </section>
        </div>
      </aside>

      <main className="flex min-w-0 flex-1 flex-col">
        <header className="flex items-center justify-between gap-3 border-b border-slate-200 px-5 py-3">
          <button type="button" onClick={() => setSidebarOpen((open) => !open)} aria-expanded={sidebarOpen} aria-label="Toggle wiki pages"
            className="rounded-md border border-slate-200 p-1.5 text-slate-600 hover:bg-slate-50 md:hidden">
            <FileText className="h-4 w-4" />
          </button>
          <div className="min-w-0 flex-1">
            <h1 className="truncate text-base font-semibold">{isEditing ? (page ? 'Edit wiki page' : 'New wiki page') : page?.title ?? 'Workspace wiki'}</h1>
            {page && <p className="truncate text-xs text-slate-500">{page.path}</p>}
          </div>
          <div className="flex shrink-0 items-center gap-2">
            <button type="button" onClick={() => { setQuickOpen(true); setQuickQuery('') }}
              className="hidden items-center gap-2 rounded-lg border border-slate-200 px-2.5 py-1.5 text-xs text-slate-600 hover:bg-slate-50 sm:inline-flex">
              <Search className="h-3.5 w-3.5" /> Quick open <kbd className="rounded bg-slate-100 px-1">Ctrl P</kbd>
            </button>
            <Link to="/" onClick={confirmLeave} className="rounded-lg border border-slate-200 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50">Chat</Link>
          </div>
        </header>

        {(pageError || notice) && (
          <div className={`border-b px-5 py-2 text-sm ${pageError ? 'border-rose-200 bg-rose-50 text-rose-700' : 'border-emerald-200 bg-emerald-50 text-emerald-800'}`}
            role={pageError ? 'alert' : 'status'}>
            {pageError ?? notice}
            {pageError && <button type="button" onClick={() => setPageError(null)} className="ml-3 underline">Dismiss</button>}
          </div>
        )}

        {isEditing ? (
          <div className="flex min-h-0 flex-1 flex-col">
            <div className="flex flex-wrap items-end gap-3 border-b border-slate-200 px-5 py-3">
              <label className="min-w-48 flex-1 text-xs font-medium text-slate-600">
                Title
                <input value={draftTitle} onChange={(event) => {
                  setDraftTitle(event.target.value)
                  if (!page) setDraftPath(slugFromTitle(event.target.value))
                }} aria-label="Page title"
                  className="mt-1 block w-full rounded-md border border-slate-300 px-2.5 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none" />
              </label>
              <label className="min-w-48 flex-1 text-xs font-medium text-slate-600">
                Path
                <input value={draftPath} onChange={(event) => setDraftPath(event.target.value)} aria-label="Page path"
                  className="mt-1 block w-full rounded-md border border-slate-300 px-2.5 py-2 font-mono text-sm text-slate-900 focus:border-indigo-500 focus:outline-none" />
              </label>
              <button type="button" disabled={isSaving || !draftTitle.trim() || !draftPath.trim()} onClick={() => void savePage()}
                className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-50">
                <Save className="h-4 w-4" /> {isSaving ? 'Saving...' : 'Save'}
              </button>
              <button type="button" onClick={async () => {
                if (!page) {
                  setIsEditing(false)
                } else if (
                  draftTitle === page.title &&
                  draftPath === page.path.replace(/\.md$/i, '') &&
                  draftContent === page.content
                ) {
                  setIsEditing(false)
                } else if (await confirm(DISCARD_DRAFT)) {
                  setIsEditing(false)
                  setDraftTitle(page.title)
                  setDraftPath(page.path.replace(/\.md$/i, ''))
                  setDraftContent(page.content)
                }
              }} className="rounded-lg border border-slate-200 px-3 py-2 text-sm text-slate-700 hover:bg-slate-50">Cancel</button>
            </div>
            <div className="grid min-h-0 flex-1 grid-cols-1 divide-y divide-slate-200 lg:grid-cols-2 lg:divide-x lg:divide-y-0">
              <div className="relative min-h-0 p-4">
                <label htmlFor="wiki-editor" className="sr-only">Markdown content</label>
                <textarea id="wiki-editor" ref={editorRef} value={draftContent}
                  onChange={(event) => {
                    setDraftContent(event.target.value)
                    setLinkSuggestions([])
                  }} onKeyDown={handleEditorKeyDown}
                  placeholder="Write Markdown. Link pages with [[Page]] or [[Page|alias]]."
                  className="h-full min-h-56 w-full resize-none rounded-lg border border-slate-200 p-3 font-mono text-sm leading-relaxed focus:border-indigo-500 focus:outline-none" />
                {autocompleteQuery !== null && (
                  <div role="listbox" aria-label="Wiki page suggestions"
                    className="absolute bottom-8 left-8 z-10 max-h-56 w-72 overflow-y-auto rounded-lg border border-slate-200 bg-white p-1 shadow-xl">
                    {linkSuggestions.map((item) => (
                      <button key={item.path} type="button" role="option" onClick={() => insertWikiSuggestion(item.title)}
                        className="block w-full rounded px-2.5 py-2 text-left text-sm text-slate-700 hover:bg-indigo-50 hover:text-indigo-700">
                        {item.title}<span className="ml-2 text-xs text-slate-400">{item.path}</span>
                      </button>
                    ))}
                    {autocompleteQuery.trim() && !linkSuggestions.some((item) => item.title.toLowerCase() === autocompleteQuery.trim().toLowerCase()) && (
                      <button type="button" role="option" onClick={() => insertWikiSuggestion(autocompleteQuery.trim())}
                        className="block w-full rounded px-2.5 py-2 text-left text-sm font-medium text-indigo-700 hover:bg-indigo-50">
                        <WandSparkles className="mr-1 inline h-3.5 w-3.5" /> Create “{autocompleteQuery.trim()}”
                      </button>
                    )}
                  </div>
                )}
              </div>
              <section aria-label="Markdown preview" className="min-h-0 overflow-y-auto p-5">
                <h2 className="mb-3 text-xs font-semibold uppercase tracking-wide text-slate-400">Live preview</h2>
                <MarkdownContent content={draftContent || 'Nothing to preview yet.'} onWikiLink={selectWikiTarget} wikiLinks={page?.links} />
              </section>
            </div>
          </div>
        ) : page ? (
          <div className="min-h-0 flex-1 overflow-y-auto">
            <div className="mx-auto max-w-4xl px-6 py-7">
              <div className="mb-6 flex items-start justify-between gap-4">
                <div>
                  <h2 className="text-3xl font-bold tracking-tight text-slate-900">{page.title}</h2>
                  <p className="mt-1 text-xs text-slate-500">Updated {new Date(page.updatedAt).toLocaleString()}</p>
                </div>
                <div className="flex gap-2">
                  <button type="button" onClick={startEditing} className="rounded-lg border border-slate-200 px-3 py-1.5 text-sm text-slate-700 hover:bg-slate-50">Edit</button>
                  <button type="button" onClick={() => void deletePage()} aria-label={`Delete ${page.title}`}
                    className="rounded-lg border border-slate-200 p-1.5 text-slate-500 hover:border-rose-200 hover:bg-rose-50 hover:text-rose-700">
                    <Trash2 className="h-4 w-4" />
                  </button>
                </div>
              </div>
              <article className="prose max-w-none">
                <MarkdownContent content={page.content} onWikiLink={selectWikiTarget} wikiLinks={page.links} />
              </article>
              {page.links.length > 0 && (
                <section className="mt-8 border-t border-slate-200 pt-4">
                  <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-slate-400">Links</h3>
                  <div className="flex flex-wrap gap-2">
                    {page.links.map((item, index) => (
                      <button key={`${item.target}-${index}`} type="button" onClick={() => selectWikiTarget(item.target)}
                        className={`rounded-full border px-2.5 py-1 text-xs ${item.isBroken ? 'border-rose-200 bg-rose-50 text-rose-700' : 'border-indigo-200 bg-indigo-50 text-indigo-700'}`}>
                        {item.alias || item.target}{item.isBroken ? ' · create page' : ''}
                      </button>
                    ))}
                  </div>
                </section>
              )}
              <section className="mt-8 border-t border-slate-200 pt-4">
                <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-slate-400">Backlinks</h3>
                {backlinks.length ? (
                  <div className="flex flex-wrap gap-2">
                    {backlinks.map((item) => (
                      <button key={item.path} type="button" onClick={() => choosePath(item.path)}
                        className="rounded-full border border-slate-200 px-2.5 py-1 text-xs text-slate-700 hover:bg-slate-50">
                        {item.title}
                      </button>
                    ))}
                  </div>
                ) : <p className="text-sm text-slate-500">No pages link here yet.</p>}
              </section>
            </div>
          </div>
        ) : selectedPath && !pageError ? (
          <div role="status" className="flex flex-1 items-center justify-center p-8 text-sm text-slate-500">Loading page...</div>
        ) : pages.length > 0 ? (
          <div className="flex flex-1 items-start justify-center overflow-y-auto p-6">
            <section aria-label="Wiki pages" className="w-full max-w-xl">
              <h2 className="text-lg font-semibold text-slate-900">Your workspace wiki</h2>
              <p className="mt-1 text-sm text-slate-500">{pages.length} {pages.length === 1 ? 'page' : 'pages'}. Pick one to open it, or start a new page.</p>
              <ul className="mt-4 divide-y divide-slate-100 rounded-lg border border-slate-200 bg-white">
                {[...recent, ...pages.filter((item) => !recent.some((r) => r.path === item.path))].map((item) => (
                  <li key={item.path}>
                    <button type="button" onClick={() => choosePath(item.path)} className="flex w-full flex-col px-3 py-2 text-left hover:bg-slate-50">
                      <span className="text-sm font-medium text-slate-900">{item.title}</span>
                      <span className="text-xs text-slate-500">{item.path}</span>
                    </button>
                  </li>
                ))}
              </ul>
              <button type="button" onClick={() => startNewPage()} className="mt-4 inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
                <Plus className="h-4 w-4" /> New page
              </button>
            </section>
          </div>
        ) : (
          <div className="flex flex-1 items-center justify-center p-8 text-center">
            <div className="max-w-md">
              <div className="mx-auto mb-4 flex h-12 w-12 items-center justify-center rounded-2xl bg-indigo-50 text-indigo-600"><FileText className="h-6 w-6" /></div>
              <h2 className="text-lg font-semibold text-slate-900">Your workspace wiki</h2>
              <p className="mt-2 text-sm text-slate-500">Create Markdown pages, connect them with wiki links, and reference them in chat with @wiki.</p>
              <button type="button" onClick={() => startNewPage()} className="mt-5 inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
                <Plus className="h-4 w-4" /> Create your first page
              </button>
            </div>
          </div>
        )}
      </main>

      {quickOpen && (
        <div className="fixed inset-0 z-30 flex items-start justify-center bg-slate-950/30 px-4 pt-[15vh]" role="presentation" onMouseDown={(event) => {
          if (event.target === event.currentTarget) setQuickOpen(false)
        }}>
          <section role="dialog" aria-modal="true" aria-label="Quick open wiki page"
            className="w-full max-w-xl overflow-hidden rounded-xl border border-slate-200 bg-white shadow-2xl">
            <label className="flex items-center gap-3 border-b border-slate-200 px-4 py-3">
              <Search className="h-4 w-4 text-slate-400" />
              <input ref={quickInputRef} value={quickQuery} onChange={(event) => { setQuickQuery(event.target.value); setQuickIndex(0) }}
                onKeyDown={handleQuickKeyDown} placeholder="Open a wiki page..." aria-label="Quick open search"
                role="combobox" aria-expanded="true" aria-controls="quick-open-results" aria-autocomplete="list"
                aria-activedescendant={quickResults[quickIndex] ? `quick-open-option-${quickIndex}` : undefined}
                className="min-w-0 flex-1 text-sm outline-none" />
              <kbd className="rounded bg-slate-100 px-1.5 py-0.5 text-xs text-slate-500">Esc</kbd>
            </label>
            <ul id="quick-open-results" role="listbox" aria-label="Matching wiki pages" className="max-h-80 overflow-y-auto p-1">
              {quickResults.map((item, index) => (
                <li key={item.path} role="presentation">
                  <button type="button" role="option" id={`quick-open-option-${index}`} aria-selected={index === quickIndex} tabIndex={-1} onMouseEnter={() => setQuickIndex(index)} onClick={() => { choosePath(item.path); setQuickOpen(false) }}
                    className={`flex w-full items-center gap-3 rounded-lg px-3 py-2.5 text-left ${index === quickIndex ? 'bg-indigo-50 text-indigo-700' : 'text-slate-700 hover:bg-slate-50'}`}>
                    <FileText className="h-4 w-4 shrink-0" />
                    <span className="min-w-0 flex-1 truncate text-sm font-medium">{item.title}</span>
                    <span className="truncate text-xs text-slate-400">{item.path}</span>
                  </button>
                </li>
              ))}
              {quickResults.length === 0 && <li role="presentation" className="px-3 py-6 text-center text-sm text-slate-500">No matching wiki pages.</li>}
            </ul>
          </section>
        </div>
      )}
    </div>
  )
}
