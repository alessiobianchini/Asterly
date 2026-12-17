import { beforeEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { WikiPageView } from './WikiPage'
import type { WikiPage, WikiPageSummary } from '../types/api'
import { ConfirmProvider } from '../components/ui/ConfirmDialog/ConfirmDialog'

const api = vi.hoisted(() => ({
  createWikiPage: vi.fn(),
  deleteWikiPage: vi.fn(),
  fetchWikiBacklinks: vi.fn(),
  fetchWikiPage: vi.fn(),
  fetchWikiWorkspace: vi.fn(),
  renameWikiPage: vi.fn(),
  searchWikiPages: vi.fn(),
  suggestWikiPages: vi.fn(),
  updateWikiPage: vi.fn(),
  createdPage: null as WikiPage | null,
}))

vi.mock('../api/client', () => api)

const startSummary: WikiPageSummary = {
  path: 'guides/start.md',
  title: 'Start',
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
  lastOpenedAt: null,
}

const startPage: WikiPage = {
  ...startSummary,
  content: 'Continue to [[Missing]].',
  links: [{ target: 'Missing', alias: null, path: null, isBroken: true }],
}

function renderWiki(initialEntry = '/wiki') {
  return render(
    <ConfirmProvider>
      <MemoryRouter initialEntries={[initialEntry]}>
        <WikiPageView />
      </MemoryRouter>
    </ConfirmProvider>,
  )
}

describe('WikiPageView', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    api.createdPage = null
    api.fetchWikiWorkspace.mockImplementation(async () => ({
      pages: api.createdPage ? [{ ...api.createdPage, content: undefined, links: undefined }] : [],
      recent: [],
    }))
    api.fetchWikiPage.mockImplementation(async () => api.createdPage)
    api.fetchWikiBacklinks.mockResolvedValue([])
    api.searchWikiPages.mockResolvedValue([])
    api.suggestWikiPages.mockResolvedValue([])
    api.renameWikiPage.mockResolvedValue({ page: startPage, rewrittenBacklinks: [] })
    api.updateWikiPage.mockImplementation(async (_path: string, request: { title: string; content: string }) => ({
      ...(api.createdPage ?? startPage),
      title: request.title,
      content: request.content,
    }))
    api.createWikiPage.mockImplementation(async (request: { path: string; title: string; content: string }) => {
      api.createdPage = {
        path: request.path.endsWith('.md') ? request.path : `${request.path}.md`,
        title: request.title,
        content: request.content,
        createdAt: '2026-01-01T00:00:00Z',
        updatedAt: '2026-01-01T00:00:00Z',
        lastOpenedAt: null,
        links: [],
      }
      return api.createdPage
    })
  })

  it('lists the existing pages on the landing view instead of the first-run empty state', async () => {
    const second: WikiPageSummary = { ...startSummary, path: 'guides/setup.md', title: 'Setup' }
    api.fetchWikiWorkspace.mockImplementation(async () => ({ pages: [startSummary, second], recent: [second] }))
    renderWiki()

    const landing = await screen.findByRole('region', { name: 'Wiki pages' })
    expect(screen.queryByRole('button', { name: /Create your first page/ })).not.toBeInTheDocument()
    expect(landing).toHaveTextContent('2 pages')
    fireEvent.click(within(landing).getByRole('button', { name: /Setup/ }))
    await waitFor(() => expect(api.fetchWikiPage).toHaveBeenCalledWith('guides/setup.md'))
  })

  it('still invites the user to create the first page when the wiki is empty', async () => {
    renderWiki()

    expect(await screen.findByRole('button', { name: /Create your first page/ })).toBeInTheDocument()
  })

  it('names the browser tab after the Wiki', async () => {
    renderWiki()

    await waitFor(() => expect(document.title).toBe('Wiki · Asterly'))
  })

  it('creates a Markdown page and renders a live preview', async () => {
    renderWiki()

    fireEvent.click(await screen.findByRole('button', { name: 'Create your first page' }))
    fireEvent.change(screen.getByRole('textbox', { name: 'Page title' }), { target: { value: 'Runbook' } })
    fireEvent.change(screen.getByRole('textbox', { name: 'Markdown content' }), { target: { value: '# Setup\nA useful guide.' } })
    expect(screen.getByRole('heading', { name: 'Setup' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(api.createWikiPage).toHaveBeenCalledWith({
      path: 'runbook.md',
      title: 'Runbook',
      content: '# Setup\nA useful guide.',
    }))
    expect(await screen.findByRole('heading', { level: 1, name: 'Runbook' })).toBeInTheDocument()
  })

  it('opens a missing wiki link as a new page draft', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.fetchWikiPage.mockResolvedValue(startPage)
    renderWiki('/wiki?page=guides%2Fstart.md')

    fireEvent.click(await screen.findByRole('button', { name: 'Missing' }))

    expect(await screen.findByRole('heading', { name: 'New wiki page' })).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Page title' })).toHaveValue('Missing')
  })

  it('suggests wiki links while editing and supports quick open', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.fetchWikiPage.mockResolvedValue(startPage)
    api.suggestWikiPages.mockResolvedValue([startSummary])
    renderWiki('/wiki?page=guides%2Fstart.md')

    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
    const editor = screen.getByRole('textbox', { name: 'Markdown content' })
    fireEvent.change(editor, { target: { value: 'See [[Sta' } })
    fireEvent.click(await screen.findByRole('option', { name: /Start/ }))
    expect(editor).toHaveValue('See [[Start]]')

    fireEvent.keyDown(window, { key: 'p', ctrlKey: true })
    expect(await screen.findByRole('dialog', { name: 'Quick open wiki page' })).toBeInTheDocument()
  })

  it('quick open keeps focus inside, exposes the active option, closes on Escape and restores focus', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.fetchWikiPage.mockResolvedValue(startPage)
    renderWiki('/wiki?page=guides%2Fstart.md')

    const editButton = await screen.findByRole('button', { name: 'Edit' })
    editButton.focus()
    fireEvent.keyDown(window, { key: 'p', ctrlKey: true })
    const input = await screen.findByRole('combobox', { name: 'Quick open search' })
    await waitFor(() => expect(input).toHaveFocus())

    const option = await screen.findByRole('option', { name: /Start/ })
    expect(input).toHaveAttribute('aria-activedescendant', option.id)
    expect(option).toHaveAttribute('aria-selected', 'true')

    fireEvent.keyDown(input, { key: 'Tab' })
    expect(input).toHaveFocus()

    fireEvent.keyDown(document.body, { key: 'Escape' })
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Quick open wiki page' })).not.toBeInTheDocument())
    expect(editButton).toHaveFocus()
  })

  it('asks before closing the window while a draft is unsaved', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.fetchWikiPage.mockResolvedValue(startPage)
    renderWiki('/wiki?page=guides%2Fstart.md')

    const clean = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(clean)
    expect(clean.defaultPrevented).toBe(false)

    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
    fireEvent.change(screen.getByRole('textbox', { name: 'Markdown content' }), { target: { value: 'changed' } })
    const dirty = new Event('beforeunload', { cancelable: true })
    window.dispatchEvent(dirty)
    expect(dirty.defaultPrevented).toBe(true)
  })

  it('keeps the draft when the Chat link is cancelled', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.fetchWikiPage.mockResolvedValue(startPage)
    renderWiki('/wiki?page=guides%2Fstart.md')

    fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
    fireEvent.change(screen.getByRole('textbox', { name: 'Markdown content' }), { target: { value: 'changed' } })
    fireEvent.click(screen.getByRole('link', { name: 'Chat' }))

    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(screen.getByRole('textbox', { name: 'Markdown content' })).toHaveValue('changed')
  })

  it('shows a loading state, not the empty workspace, while a requested page loads', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.fetchWikiPage.mockReturnValue(new Promise(() => {}))
    renderWiki('/wiki?page=guides%2Fstart.md')

    expect(await screen.findByText('Loading page...')).toBeInTheDocument()
    expect(screen.queryByText('Create your first page')).not.toBeInTheDocument()
  })

  it('says Searching while the search debounce is pending and never shows literal asterisks in the preview', async () => {
    api.fetchWikiWorkspace.mockResolvedValue({ pages: [startSummary], recent: [] })
    api.searchWikiPages.mockReturnValue(new Promise(() => {}))
    renderWiki()

    fireEvent.change(await screen.findByPlaceholderText('Search wiki...'), { target: { value: 'sta' } })
    expect(screen.getByText('Searching...')).toBeInTheDocument()
    expect(screen.queryByText('No matches.')).not.toBeInTheDocument()

    fireEvent.change(screen.getByPlaceholderText('Search wiki...'), { target: { value: '' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create wiki page' }))
    expect(screen.getByText('Nothing to preview yet.')).toBeInTheDocument()
  })
})
