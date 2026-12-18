import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { SettingsPage } from './SettingsPage'

it('navigates the vertical settings rail using arrows, Home and End with a linked tabpanel', async () => {
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => new Response('[]'))
  const view = render(<MemoryRouter initialEntries={['/settings?tab=bots']}><SettingsPage /></MemoryRouter>)
  await screen.findByRole('heading', { name: 'Bots' })
  expect(screen.getByRole('tablist', { name: 'Settings sections' })).toHaveAttribute('aria-orientation', 'vertical')
  const bots = screen.getByRole('tab', { name: 'Bots' })
  bots.focus()
  fireEvent.keyDown(bots, { key: 'ArrowDown' })
  const rooms = screen.getByRole('tab', { name: 'Rooms' })
  expect(rooms).toHaveFocus()
  expect(rooms).toHaveAttribute('aria-selected', 'true')
  expect(screen.getByRole('tabpanel', { name: 'Rooms' })).toBeInTheDocument()
  fireEvent.keyDown(rooms, { key: 'End' })
  expect(screen.getByRole('tab', { name: 'Import & Export' })).toHaveFocus()
  fireEvent.keyDown(screen.getByRole('tab', { name: 'Import & Export' }), { key: 'Home' })
  expect(bots).toHaveFocus()
  fireEvent.keyDown(bots, { key: 'ArrowUp' })
  expect(screen.getByRole('tab', { name: 'Import & Export' })).toHaveFocus()
  view.unmount()
  fetchMock.mockRestore()
})

it('filters settings sections by name, keyword and item, and opens the first match on Enter', async () => {
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) =>
    new Response(String(input).endsWith('/api/bots') ? JSON.stringify([{ id: 'b1', name: 'Researcher' }]) : '[]'))
  const view = render(<MemoryRouter initialEntries={['/settings']}><SettingsPage /></MemoryRouter>)
  await screen.findByRole('heading', { name: 'Bots' })
  fireEvent.keyDown(document.body, { key: '/' })
  const search = screen.getByRole('searchbox', { name: 'Search settings' })
  expect(search).toHaveFocus()

  fireEvent.change(search, { target: { value: 'backup' } })
  expect(screen.getAllByRole('tab').map((tab) => tab.id)).toEqual(['settings-tab-transfer'])
  fireEvent.keyDown(search, { key: 'Enter' })
  expect(screen.getByRole('tab', { name: 'Import & Export' })).toHaveFocus()
  expect(screen.getByRole('heading', { name: 'Import & Export' })).toBeInTheDocument()

  fireEvent.change(search, { target: { value: 'research' } })
  expect(screen.getByRole('tab', { name: 'Bots' })).toHaveAccessibleDescription('1 match')
  expect(screen.queryByRole('tab', { name: 'Rooms' })).not.toBeInTheDocument()

  fireEvent.change(search, { target: { value: 'zzz' } })
  expect(screen.queryAllByRole('tab')).toHaveLength(0)
  expect(screen.getByRole('status')).toHaveTextContent('No settings match')
  fireEvent.keyDown(search, { key: 'Escape' })
  expect(screen.getAllByRole('tab')).toHaveLength(10)
  view.unmount()
  fetchMock.mockRestore()
})

const BOT_1_ID = '22222222-2222-2222-2222-222222222222'
const ENDPOINT_1_ID = '55555555-5555-5555-5555-555555555555'
const PLUGIN_1_ID = '66666666-6666-6666-6666-666666666666'

const initialBots = [
  {
    id: BOT_1_ID,
    name: 'Researcher',
    roleDescription: 'Investigates topics and gathers evidence.',
    systemPrompt: 'You are Researcher.',
    isEnabled: true,
    avatarIcon: 'Search',
    avatarColor: '#6366f1',
    llmEndpointId: ENDPOINT_1_ID,
    baseUrlOverride: null,
    hasApiKeyOverride: false,
    modelIdOverride: null,
    approvalPolicy: 'CriticalOnly',
    pluginBindingsJson: '[]',
    mcpServerIdsJson: '[]',
    createdAt: '2026-11-27T10:00:00Z',
  },
]

const initialEndpoints = [
  {
    id: ENDPOINT_1_ID,
    name: 'freellmapi',
    provider: 'OpenAiCompatible',
    baseUrl: 'https://freellmapi.example.com/v1',
    hasApiKey: true,
    modelId: 'gpt-4o-mini',
    apiVersion: null as string | null,
    isDefault: true,
    createdAt: '2026-11-27T10:00:00Z',
  },
]

const initialPlugins = [
  {
    id: PLUGIN_1_ID,
    name: 'filesystem-mcp',
    kind: 'MCP',
    endpointOrCommand: 'npx @modelcontextprotocol/server-filesystem /workspace',
    isEnabled: true,
    configJson: '{}',
    createdAt: '2026-11-27T10:00:00Z',
  },
]

function jsonResponse(data: unknown, status = 200) {
  return new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function setupFetchMock() {
  let bots = structuredClone(initialBots)
  let endpoints = structuredClone(initialEndpoints)
  let plugins = structuredClone(initialPlugins)

  const spy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = typeof input === 'string' ? input : input.toString()
    const method = (init?.method ?? 'GET').toUpperCase()
    const body = init?.body ? JSON.parse(String(init.body)) : undefined

    if (url.endsWith('/api/bots') && method === 'GET') {
      return jsonResponse(bots)
    }
    if (url.endsWith('/api/bots') && method === 'POST') {
      const created = {
        id: '22222222-2222-2222-2222-999999999999',
        name: body.name,
        roleDescription: body.roleDescription ?? '',
        systemPrompt: body.systemPrompt ?? '',
        isEnabled: body.isEnabled ?? true,
        avatarIcon: body.avatarIcon ?? 'Bot',
        avatarColor: body.avatarColor ?? '#6366f1',
        llmEndpointId: body.llmEndpointId ?? null,
        baseUrlOverride: body.baseUrlOverride ?? null,
        hasApiKeyOverride: Boolean(body.apiKeyOverride),
        modelIdOverride: body.modelIdOverride ?? null,
        approvalPolicy: body.approvalPolicy ?? 'CriticalOnly',
        pluginBindingsJson: body.pluginBindingsJson ?? '[]',
        mcpServerIdsJson: body.mcpServerIdsJson ?? '[]',
        createdAt: '2026-11-27T11:00:00Z',
      }
      bots = [...bots, created]
      return jsonResponse(created, 201)
    }
    if (url.includes('/api/bots/') && method === 'PUT') {
      const id = url.split('/').pop()!
      bots = bots.map((b) =>
        b.id === id
          ? {
              ...b,
              ...body,
              hasApiKeyOverride: body.apiKeyOverride ? true : b.hasApiKeyOverride,
            }
          : b,
      )
      return jsonResponse(bots.find((b) => b.id === id))
    }
    if (url.includes('/api/bots/') && method === 'DELETE') {
      const id = url.split('/').pop()!
      bots = bots.filter((b) => b.id !== id)
      return new Response(null, { status: 204 })
    }

    if (url.endsWith('/api/endpoints') && method === 'GET') {
      return jsonResponse(endpoints)
    }
    if (url.endsWith('/api/endpoints') && method === 'POST') {
      const created = {
        id: '55555555-5555-5555-5555-999999999999',
        name: body.name,
        provider: body.provider ?? 'OpenAiCompatible',
        baseUrl: body.baseUrl,
        hasApiKey: Boolean(body.apiKey),
        modelId: body.modelId || 'default',
        apiVersion: (body.apiVersion as string | null | undefined) ?? null,
        isDefault: Boolean(body.isDefault),
        createdAt: '2026-11-27T11:00:00Z',
      }
      endpoints = [...endpoints, created]
      return jsonResponse(created, 201)
    }
    if (url.endsWith('/discover-models') && method === 'POST') {
      return jsonResponse({ models: ['gpt-4o-mini', 'llama-3.3-70b-versatile', 'qwen-2.5-coder'] })
    }
    if (url.includes('/api/endpoints/') && method === 'PUT') {
      const id = url.split('/').pop()!
      endpoints = endpoints.map((e) =>
        e.id === id
          ? {
              ...e,
              name: body.name,
              provider: body.provider ?? e.provider,
              baseUrl: body.baseUrl,
              hasApiKey: body.apiKey ? true : e.hasApiKey,
              modelId: body.modelId ?? e.modelId,
              apiVersion: body.apiVersion !== undefined ? body.apiVersion : e.apiVersion,
              isDefault: body.isDefault ?? e.isDefault,
            }
          : e,
      )
      return jsonResponse(endpoints.find((e) => e.id === id))
    }
    if (url.includes('/api/endpoints/') && method === 'DELETE') {
      const id = url.split('/').pop()!
      endpoints = endpoints.filter((e) => e.id !== id)
      return new Response(null, { status: 204 })
    }

    if (url.endsWith('/api/plugins') && method === 'GET') {
      return jsonResponse(plugins)
    }
    if (url.endsWith('/api/plugins') && method === 'POST') {
      const created = {
        id: '66666666-6666-6666-6666-999999999999',
        name: body.name,
        kind: body.kind ?? 'MCP',
        endpointOrCommand: body.endpointOrCommand ?? '',
        isEnabled: body.isEnabled ?? true,
        configJson: body.configJson ?? '{}',
        createdAt: '2026-11-27T11:00:00Z',
      }
      plugins = [...plugins, created]
      return jsonResponse(created, 201)
    }
    if (url.includes('/api/plugins/') && method === 'PUT') {
      const id = url.split('/').pop()!
      plugins = plugins.map((p) => (p.id === id ? { ...p, ...body } : p))
      return jsonResponse(plugins.find((p) => p.id === id))
    }
    if (url.includes('/api/plugins/') && method === 'DELETE') {
      const id = url.split('/').pop()!
      plugins = plugins.filter((p) => p.id !== id)
      return new Response(null, { status: 204 })
    }

    if (url.endsWith('/api/rooms') && method === 'GET') {
      return jsonResponse([])
    }

    if (url.endsWith('/api/audit/plugin-usage') && method === 'GET') {
      return jsonResponse({ byPlugin: [], byBot: [] })
    }

    return new Response('Not Found', { status: 404 })
  })

  return spy
}

describe('SettingsPage', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('names the browser tab after the selected Settings category', async () => {
    setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=audit']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => expect(document.title).toBe('Settings – Audit · Asterly'))
  })

  it('creates a new bot via the Bots tab form', async () => {
    const fetchSpy = setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /new bot/i }))

    fireEvent.change(screen.getByLabelText(/bot name/i), { target: { value: 'Planner' } })
    fireEvent.change(screen.getByLabelText(/role description/i), {
      target: { value: 'Breaks work into steps.' },
    })
    fireEvent.change(screen.getByLabelText(/system prompt/i), {
      target: { value: 'You are Planner.' },
    })
    fireEvent.change(screen.getByLabelText(/approval policy/i), {
      target: { value: 'Always' },
    })

    fireEvent.click(screen.getByRole('button', { name: /create bot/i }))

    await waitFor(() => {
      expect(screen.getByText('Planner')).toBeInTheDocument()
    })

    expect(fetchSpy).toHaveBeenCalledWith(
      expect.stringContaining('/api/bots'),
      expect.objectContaining({ method: 'POST' }),
    )
  })

  it('preserves llmEndpointId and avatarColor when toggling bot isEnabled', async () => {
    const fetchSpy = setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    const toggleButton = screen.getByRole('button', { name: /toggle researcher/i })
    fireEvent.click(toggleButton)

    await waitFor(() => {
      const putCall = fetchSpy.mock.calls.find(
        ([url, init]) =>
          typeof url === 'string' &&
          url.includes(`/api/bots/${BOT_1_ID}`) &&
          init?.method === 'PUT',
      )
      expect(putCall).toBeDefined()
      const payload = JSON.parse(String(putCall![1]?.body))
      expect(payload.isEnabled).toBe(false)
      expect(payload.llmEndpointId).toBe(ENDPOINT_1_ID)
      expect(payload.avatarColor).toBe('#6366f1')
      expect(payload.apiKeyOverride).toBeNull()
    })
  })

  it('updates freellmapi endpoint BaseUrl and discovers models', async () => {
    const fetchSpy = setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('tab', { name: /llm endpoints/i }))

    await waitFor(() => {
      expect(screen.getByText('freellmapi')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /edit freellmapi/i }))

    const baseUrlInput = screen.getByLabelText(/base url/i)
    fireEvent.change(baseUrlInput, {
      target: { value: 'https://updated-freellmapi.example.com/v1' },
    })

    fireEvent.click(screen.getByRole('button', { name: /save endpoint/i }))

    await waitFor(() => {
      expect(screen.getByText('https://updated-freellmapi.example.com/v1')).toBeInTheDocument()
    })

    const putCall = fetchSpy.mock.calls.find(
      ([url, init]) =>
        typeof url === 'string' &&
        url.includes(`/api/endpoints/${ENDPOINT_1_ID}`) &&
        init?.method === 'PUT',
    )
    expect(putCall).toBeDefined()
    const putPayload = JSON.parse(String(putCall![1]?.body))
    expect(putPayload.baseUrl).toBe('https://updated-freellmapi.example.com/v1')
    expect(putPayload.apiKey).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: /discover models/i }))

    await waitFor(() => {
      expect(screen.getByText('llama-3.3-70b-versatile')).toBeInTheDocument()
    })
  })

  it('adds and toggles an entry in the Plugins & MCP tab', async () => {
    const fetchSpy = setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('tab', { name: /plugins & mcp/i }))

    await waitFor(() => {
      expect(screen.getByText('filesystem-mcp')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /add plugin/i }))
    fireEvent.click(screen.getByRole('radio', { name: 'MCP' }))

    fireEvent.change(screen.getByLabelText(/plugin name/i), {
      target: { value: 'github-mcp' },
    })
    fireEvent.change(screen.getByLabelText(/endpoint or command/i), {
      target: { value: 'https://mcp.github.example.com' },
    })

    fireEvent.click(screen.getByRole('button', { name: /create plugin/i }))

    await waitFor(() => {
      expect(screen.getByText('github-mcp')).toBeInTheDocument()
    })

    const toggleCheckbox = screen.getByRole('checkbox', { name: /toggle filesystem-mcp/i })
    fireEvent.click(toggleCheckbox)

    await waitFor(() => {
      const putCall = fetchSpy.mock.calls.find(
        ([url, init]) =>
          typeof url === 'string' &&
          url.includes(`/api/plugins/${PLUGIN_1_ID}`) &&
          init?.method === 'PUT',
      )
      expect(putCall).toBeDefined()
      const payload = JSON.parse(String(putCall![1]?.body))
      expect(payload.isEnabled).toBe(false)
    })
  })

  it('creates an Azure OpenAI endpoint with provider selection and API version', async () => {
    const fetchSpy = setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('tab', { name: /llm endpoints/i }))
    await waitFor(() => {
      expect(screen.getByText('freellmapi')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /new endpoint/i }))

    fireEvent.change(screen.getByLabelText(/provider/i), {
      target: { value: 'AzureOpenAI' },
    })

    expect(screen.getByLabelText(/api version/i)).toHaveValue('2024-10-21')
    expect(screen.getByLabelText(/deployment name/i)).toBeInTheDocument()

    fireEvent.change(screen.getByLabelText(/endpoint name/i), {
      target: { value: 'azure-prod' },
    })
    fireEvent.change(screen.getByLabelText(/deployment name/i), {
      target: { value: 'gpt-4o-prod' },
    })
    fireEvent.change(screen.getByLabelText(/base url/i), {
      target: { value: 'https://contoso.openai.azure.com' },
    })
    fireEvent.change(screen.getByLabelText(/api key/i), {
      target: { value: 'az-secret' },
    })

    fireEvent.click(screen.getByRole('button', { name: /create endpoint/i }))

    await waitFor(() => {
      expect(screen.getByText('azure-prod')).toBeInTheDocument()
    })

    const postCall = fetchSpy.mock.calls.find(
      ([url, init]) =>
        typeof url === 'string' &&
        url.endsWith('/api/endpoints') &&
        init?.method === 'POST',
    )
    expect(postCall).toBeDefined()
    const payload = JSON.parse(String(postCall![1]?.body))
    expect(payload.provider).toBe('AzureOpenAI')
    expect(payload.apiVersion).toBe('2024-10-21')
    expect(payload.modelId).toBe('gpt-4o-prod')
  })

  it('creates a room with assigned bots and room plugins in the Rooms tab', async () => {
    const fetchSpy = setupFetchMock()
    const origImpl = fetchSpy.getMockImplementation()!
    let rooms = [
      {
        id: '11111111-1111-1111-1111-111111111111',
        name: '#generale',
        maxConsecutiveTurns: 6,
        pluginBindingsJson: '[]',
        createdAt: '2026-11-27T10:00:00Z',
        bots: [
          {
            id: BOT_1_ID,
            name: 'Researcher',
            roleDescription: 'Investigates topics and gathers evidence.',
            avatarIcon: 'Search',
            avatarColor: '#6366f1',
            isEnabled: true,
            displayOrder: 0,
          },
        ],
      },
    ]

    fetchSpy.mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.endsWith('/api/rooms') && method === 'GET') {
        return jsonResponse(rooms)
      }
      if (url.endsWith('/api/rooms') && method === 'POST') {
        const body = JSON.parse(String(init?.body))
        const created = {
          id: '11111111-1111-1111-1111-999999999999',
          name: body.name,
          maxConsecutiveTurns: body.maxConsecutiveTurns ?? 6,
          pluginBindingsJson: body.pluginBindingsJson ?? '[]',
          createdAt: '2026-11-27T11:00:00Z',
          bots: [],
        }
        rooms = [...rooms, created]
        return jsonResponse(created, 201)
      }
      return origImpl(input, init)
    })

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('tab', { name: /^rooms$/i }))

    await waitFor(() => {
      expect(screen.getByText('#generale')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /new room/i }))

    fireEvent.change(screen.getByLabelText(/room name/i), {
      target: { value: '#architecture' },
    })
    fireEvent.change(screen.getByLabelText(/max consecutive turns/i), {
      target: { value: '10' },
    })
    fireEvent.click(screen.getByRole('checkbox', { name: /assign plugin filesystem-mcp to room/i }))

    fireEvent.click(screen.getByRole('button', { name: /create room/i }))

    await waitFor(() => {
      expect(screen.getByText('#architecture')).toBeInTheDocument()
    })

    const postCall = fetchSpy.mock.calls.find(
      ([url, init]) =>
        typeof url === 'string' &&
        url.endsWith('/api/rooms') &&
        init?.method === 'POST',
    )
    expect(postCall).toBeDefined()
    const payload = JSON.parse(String(postCall![1]?.body))
    expect(payload.name).toBe('#architecture')
    expect(payload.maxConsecutiveTurns).toBe(10)
    expect(payload.pluginBindingsJson).toBe(JSON.stringify([PLUGIN_1_ID]))
  })

  it('exports and imports full settings bundles from the Import & Export section', async () => {
    const fetchSpy = setupFetchMock()
    const origImpl = fetchSpy.getMockImplementation()!
    let importedMode: string | undefined

    const createObjectUrlSpy = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:mock-settings')
    const revokeObjectUrlSpy = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const anchorClickSpy = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})

    fetchSpy.mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.includes('/api/settings/export') && method === 'GET') {
        return jsonResponse({
          schemaVersion: 1,
          exportedAt: '2026-11-29T10:00:00Z',
          includesSecrets: false,
          endpoints: [],
          plugins: [],
          bots: [],
          rooms: [],
        })
      }
      if (url.endsWith('/api/settings/import/preview') && method === 'POST') {
        const body = JSON.parse(String(init?.body)) as { mode: string }
        return jsonResponse({
          mode: body.mode,
          endpoints: { create: 1, update: 0, remove: 0 },
          plugins: { create: 0, update: 1, remove: 0 },
          bots: { create: 2, update: 0, remove: 0 },
          rooms: { create: 1, update: 0, remove: 0 },
        })
      }
      if (url.endsWith('/api/settings/import') && method === 'POST') {
        const body = JSON.parse(String(init?.body)) as { mode: string }
        importedMode = body.mode
        return jsonResponse({
          endpointsImported: 1,
          pluginsImported: 1,
          botsImported: 2,
          roomsImported: 1,
        })
      }
      return origImpl(input, init)
    })

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('tab', { name: 'Import & Export' }))
    fireEvent.click(screen.getByRole('button', { name: /export settings/i }))
    expect(await screen.findByText(/exported settings bundle/i)).toBeInTheDocument()
    expect(createObjectUrlSpy).toHaveBeenCalled()
    expect(revokeObjectUrlSpy).toHaveBeenCalled()
    expect(anchorClickSpy).toHaveBeenCalled()

    const fileInput = screen.getByLabelText(/import settings file/i) as HTMLInputElement
    const file = new File(
      [
        JSON.stringify({
          schemaVersion: 1,
          exportedAt: '2026-11-29T10:00:00Z',
          includesSecrets: false,
          endpoints: [],
          plugins: [],
          bots: [],
          rooms: [],
        }),
      ],
      'asterly-settings.json',
      { type: 'application/json' },
    )
    Object.defineProperty(file, 'text', {
      value: () =>
        Promise.resolve(
          JSON.stringify({
            schemaVersion: 1,
            exportedAt: '2026-11-29T10:00:00Z',
            includesSecrets: false,
            endpoints: [],
            plugins: [],
            bots: [],
            rooms: [],
          }),
        ),
    })

    fireEvent.change(fileInput, { target: { files: [file] } })

    // Step 1: a preview is shown and nothing is applied yet.
    const preview = await screen.findByRole('region', { name: 'Import preview' })
    expect(within(preview).getByRole('row', { name: /bots 2 0 0/i })).toBeInTheDocument()
    expect(importedMode).toBeUndefined()

    // Step 2: the user confirms.
    fireEvent.click(within(preview).getByRole('button', { name: 'Apply import' }))
    expect(
      await screen.findByText(/imported 1 endpoints, 1 plugins, 2 bots, 1 rooms/i),
    ).toBeInTheDocument()
    expect(importedMode).toBe('merge')
    expect(screen.queryByRole('region', { name: 'Import preview' })).not.toBeInTheDocument()
  })

  it('cancels an import from the preview without applying it, and surfaces a rejected file', async () => {
    const fetchSpy = setupFetchMock()
    const origImpl = fetchSpy.getMockImplementation()!
    let applied = false
    let rejectPreview = false
    fetchSpy.mockImplementation(async (input, init) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()
      if (url.endsWith('/api/settings/import/preview') && method === 'POST') {
        if (rejectPreview) return jsonResponse({ error: "Unsupported settings schemaVersion '2'. Expected 1." }, 400)
        return jsonResponse({
          mode: 'replace',
          endpoints: { create: 0, update: 0, remove: 1 },
          plugins: { create: 0, update: 0, remove: 0 },
          bots: { create: 0, update: 0, remove: 3 },
          rooms: { create: 0, update: 0, remove: 2 },
        })
      }
      if (url.endsWith('/api/settings/import') && method === 'POST') {
        applied = true
        return jsonResponse({ endpointsImported: 0, pluginsImported: 0, botsImported: 0, roomsImported: 0 })
      }
      return origImpl(input, init)
    })
    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )
    await waitFor(() => expect(screen.getByText('Researcher')).toBeInTheDocument())
    fireEvent.click(screen.getByRole('tab', { name: 'Import & Export' }))
    fireEvent.change(screen.getByLabelText('Import mode'), { target: { value: 'replace' } })
    const pick = (content: string) => {
      const file = new File([content], 'bundle.json', { type: 'application/json' })
      Object.defineProperty(file, 'text', { value: () => Promise.resolve(content) })
      fireEvent.change(screen.getByLabelText(/import settings file/i), { target: { files: [file] } })
    }

    pick('{"schemaVersion":1}')
    const preview = await screen.findByRole('region', { name: 'Import preview' })
    expect(within(preview).getByRole('alert')).toHaveTextContent(/deletes all existing/i)
    fireEvent.click(within(preview).getByRole('button', { name: 'Cancel' }))
    expect(screen.queryByRole('region', { name: 'Import preview' })).not.toBeInTheDocument()
    expect(applied).toBe(false)

    rejectPreview = true
    pick('{"schemaVersion":2}')
    expect(await screen.findByText(/Unsupported settings schemaVersion/)).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Import preview' })).not.toBeInTheDocument()

    pick('not json')
    expect(await screen.findByText('The selected file is not valid JSON.')).toBeInTheDocument()
    expect(applied).toBe(false)
  })

  it('auto-populates built-in provider defaults when selected in Add Plugin form', async () => {
    setupFetchMock()

    render(
      <MemoryRouter initialEntries={['/settings?tab=bots']}>
        <SettingsPage />
      </MemoryRouter>,
    )

    await waitFor(() => {
      expect(screen.getByText('Researcher')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('tab', { name: /plugins & mcp/i }))
    await waitFor(() => {
      expect(screen.getByText('filesystem-mcp')).toBeInTheDocument()
    })

    fireEvent.click(screen.getByRole('button', { name: /add plugin/i }))
    fireEvent.click(screen.getByRole('radio', { name: 'GitHub' }))

    expect(screen.getByLabelText(/plugin name/i)).toHaveValue('GitHub')
    expect(screen.getByLabelText(/endpoint or command/i)).toHaveValue('https://api.github.com')
  })
})

it('lists the credentials an import will leave missing before it can be applied (issue 393)', async () => {
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const url = String(input)
    if (url.endsWith('/api/settings/import/preview')) {
      const none = { create: 0, update: 0, remove: 0 }
      return new Response(JSON.stringify({
        mode: 'replace', endpoints: none, plugins: none, bots: none, rooms: none,
        credentialsMissing: ['endpoint: remote-llm', 'plugin: orders-db'],
      }))
    }
    return new Response('[]')
  })
  const view = render(<MemoryRouter initialEntries={['/settings?tab=transfer']}><SettingsPage /></MemoryRouter>)
  const input = await screen.findByLabelText('Import settings file')
  const file = new File([JSON.stringify({ schemaVersion: 1, includesSecrets: false })], 'backup.json', { type: 'application/json' })
  fireEvent.change(input, { target: { files: [file] } })

  const list = await screen.findByRole('list', { name: 'Credentials that will be missing' })
  expect(within(list).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['endpoint: remote-llm', 'plugin: orders-db'])
  expect(screen.getByText(/re-enter them after the import/i)).toBeInTheDocument()
  view.unmount()
  fetchMock.mockRestore()
})
