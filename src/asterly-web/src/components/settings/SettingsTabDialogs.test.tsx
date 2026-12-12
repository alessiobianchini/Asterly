import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { BotsSettingsTab } from './BotsSettingsTab'
import { RoomsSettingsTab } from './RoomsSettingsTab'
import { EndpointsSettingsTab } from './EndpointsSettingsTab'
import { PluginsSettingsTab } from './PluginsSettingsTab'
import { ApiError } from '../../api/client'
import type { LlmEndpointResponse, PluginResponse, RoomResponse } from '../../types/api'

vi.mock('../../api/client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/client')>()
  return {
    ...actual,
    createBot: vi.fn(),
    updateBot: vi.fn(),
    deleteBot: vi.fn(),
    fetchBotSkills: vi.fn(async () => ({ skills: [], profiles: [], licenseNotice: '' })),
    createRoom: vi.fn(),
    updateRoom: vi.fn(),
    updateRoomBots: vi.fn(),
    deleteRoom: vi.fn(),
    archiveRoom: vi.fn(),
    browseFolders: vi.fn(async (path?: string) => ({
      currentPath: path ?? 'C:\\Git',
      parentPath: path ? 'C:\\' : null,
      folders: path ? [] : [{ name: 'MyProject', fullPath: 'C:\\Git\\MyProject' }],
    })),
    getRoomIndexStatus: vi.fn(async () => null),
    refreshRoomIndex: vi.fn(async () => null),
    createEndpoint: vi.fn(),
    updateEndpoint: vi.fn(),
    deleteEndpoint: vi.fn(),
    discoverEndpointModels: vi.fn(),
    createPlugin: vi.fn(),
    updatePlugin: vi.fn(),
    deletePlugin: vi.fn(),
    testPlugin: vi.fn(),
  }
})

const { createBot, createRoom, createEndpoint, createPlugin } = await import('../../api/client')

afterEach(() => vi.clearAllMocks())

const endpoint = (over: Partial<LlmEndpointResponse> = {}): LlmEndpointResponse => ({
  id: 'e-1',
  name: 'gw',
  provider: 'OpenAiCompatible',
  baseUrl: 'https://llm.example.com/v1',
  hasApiKey: true,
  modelId: 'm',
  apiVersion: null,
  isDefault: false,
  createdAt: '2026-12-01T10:00:00Z',
  ...over,
})

const plugin = (over: Partial<PluginResponse> = {}): PluginResponse => ({
  id: 'pl-1',
  name: 'github',
  kind: 'builtin:github',
  endpointOrCommand: 'https://api.github.com',
  isEnabled: true,
  configJson: '{}',
  createdAt: '2026-12-01T10:00:00Z',
  ...over,
})

const room = (over: Partial<RoomResponse> = {}): RoomResponse => ({
  id: 'room-1',
  name: 'release',
  maxConsecutiveTurns: 6,
  createdAt: '2026-12-01T10:00:00Z',
  bots: [],
  turboModeEnabled: false,
  ...over,
})

function withinDialog() {
  return within(screen.getByRole('dialog'))
}

describe('Settings editors open in a modal dialog above the list', () => {
  it('bots: dialog shows the form and keeps the trigger and list behind it', () => {
    render(<BotsSettingsTab bots={[]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /new bot/i }))

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAccessibleName('Create New Bot')
    expect(within(dialog).getByLabelText('Bot Name')).toBeInTheDocument()
    // The trigger must stay reachable behind the dialog, not be replaced by the form.
    expect(
      screen.getByRole('button', { name: /new bot/i, hidden: false }),
    ).not.toEqual(dialog)
    expect(dialog.contains(screen.getByRole('button', { name: /new bot/i }))).toBe(false)
  })

  it('endpoints: dialog shows the form with the list still in the page', () => {
    render(<EndpointsSettingsTab endpoints={[endpoint()]} onEndpointsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /new endpoint/i }))

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAccessibleName('Add LLM Endpoint')
    expect(within(dialog).getByLabelText('Endpoint Name')).toBeInTheDocument()
    expect(screen.getByText('gw')).toBeInTheDocument()
  })

  it('rooms: dialog shows the form with the room list still in the page', () => {
    render(
      <RoomsSettingsTab rooms={[room()]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />,
    )

    fireEvent.click(screen.getByRole('button', { name: /new room/i }))

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAccessibleName('Add Chat Room')
    expect(within(dialog).getByLabelText(/room name/i)).toBeInTheDocument()
    expect(screen.getByText('release')).toBeInTheDocument()
  })

  it('plugins: dialog shows the form with the plugin list still in the page', () => {
    render(<PluginsSettingsTab plugins={[plugin()]} bots={[]} onPluginsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /add plugin/i }))

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAccessibleName('Register Plugin / MCP')
    // The form is type-first: the fields appear only after a type is chosen.
    fireEvent.click(within(dialog).getByRole('radio', { name: 'GitHub' }))
    expect(within(dialog).getByLabelText('Plugin Name')).toBeInTheDocument()
    expect(screen.getByText('github')).toBeInTheDocument()
  })

  it('editing an existing row titles the dialog with that row', () => {
    render(<EndpointsSettingsTab endpoints={[endpoint()]} onEndpointsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /^Edit gw$/ }))

    expect(screen.getByRole('dialog')).toHaveAccessibleName('Edit gw')
  })
})

describe('Dialog keyboard and guard behavior', () => {
  it('Escape closes a clean dialog and returns focus to the trigger', () => {
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />)

    const trigger = screen.getByRole('button', { name: /add plugin/i })
    // jsdom does not move focus on click the way a real browser does on mousedown.
    trigger.focus()
    fireEvent.click(trigger)
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(trigger).toHaveFocus()
  })

  it('Escape on an edited bot form asks before discarding and keeps the draft', () => {
    render(<BotsSettingsTab bots={[]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /new bot/i }))
    fireEvent.change(withinDialog().getByLabelText('Bot Name'), { target: { value: 'Draft' } })
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    expect(screen.getByRole('dialog')).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Unsaved changes' })).toBeInTheDocument()
    expect(withinDialog().getByLabelText('Bot Name')).toHaveValue('Draft')
  })

  it('Cancel on an edited room form goes through the same guard', () => {
    render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /new room/i }))
    fireEvent.change(withinDialog().getByLabelText(/room name/i), { target: { value: 'draft' } })
    fireEvent.click(withinDialog().getByRole('button', { name: /cancel/i }))

    expect(screen.getByRole('dialog')).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Unsaved changes' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /discard changes/i }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('a saved form closes the dialog without a discard prompt', async () => {
    vi.mocked(createPlugin).mockResolvedValue(plugin({ id: 'pl-2', name: 'new-mcp' }))
    const onPluginsChange = vi.fn()
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={onPluginsChange} />)

    fireEvent.click(screen.getByRole('button', { name: /add plugin/i }))
    fireEvent.click(withinDialog().getByRole('radio', { name: 'MCP' }))
    fireEvent.change(withinDialog().getByLabelText('Plugin Name'), { target: { value: 'new-mcp' } })
    fireEvent.click(withinDialog().getByRole('button', { name: /create plugin/i }))

    await waitFor(() => expect(createPlugin).toHaveBeenCalled())
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(onPluginsChange).toHaveBeenCalled()
  })
})

describe('Server validation errors stay inline in the dialog', () => {
  it.each([
    ['bots', createBot, () => render(<BotsSettingsTab bots={[]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />), /new bot/i, 'Bot Name', 'Draft', null],
    ['rooms', createRoom, () => render(<RoomsSettingsTab rooms={[]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />), /new room/i, /room name/i, 'release', null],
    ['endpoints', createEndpoint, () => render(<EndpointsSettingsTab endpoints={[]} onEndpointsChange={vi.fn()} />), /new endpoint/i, 'Endpoint Name', 'gw', null],
    ['plugins', createPlugin, () => render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />), /add plugin/i, 'Plugin Name', 'github', 'MCP'],
  ] as const)(
    '%s: a 409 keeps the dialog open and shows the message inside it',
    async (name, create, renderTab, triggerName, label, value, chooseType) => {
      void name
      vi.mocked(create).mockRejectedValue(new ApiError('name already exists', 409))
      renderTab()

      fireEvent.click(screen.getByRole('button', { name: triggerName }))
      // The plugin form is type-first: its fields only appear once a type is chosen.
      if (chooseType) {
        fireEvent.click(withinDialog().getByRole('radio', { name: chooseType }))
      }
      fireEvent.change(withinDialog().getByLabelText(label), { target: { value } })
      fireEvent.submit(withinDialog().getByRole('button', { name: /create|add|register/i }))

      await waitFor(() => expect(screen.getByRole('alert')).toBeInTheDocument())
      expect(screen.getByRole('dialog')).toBeInTheDocument()
      expect(withinDialog().getByRole('alert')).toHaveTextContent('name already exists')
    },
  )
})

describe('Rooms folder browser nested inside the editor dialog', () => {
  it('Escape closes only the folder picker, leaving the room form open', async () => {
    render(<RoomsSettingsTab rooms={[room()]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /new room/i }))
    fireEvent.click(withinDialog().getByRole('button', { name: /browse/i }))

    // Exactly one picker (the old markup rendered it three times), and it is the
    // top layer of one dialog stack. The browse call is async, so wait for it.
    const pickers = await screen.findAllByRole('dialog', { name: 'Select folder' })
    expect(pickers).toHaveLength(1)

    fireEvent.keyDown(pickers[0], { key: 'Escape' })

    await waitFor(() =>
      expect(screen.queryByRole('dialog', { name: 'Select folder' })).not.toBeInTheDocument(),
    )
    expect(screen.getByRole('dialog', { name: 'Add Chat Room' })).toBeInTheDocument()
  })

  it('picking a folder from the picker writes it into the form', async () => {
    render(<RoomsSettingsTab rooms={[room()]} bots={[]} plugins={[]} onRoomsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: /new room/i }))
    fireEvent.click(withinDialog().getByRole('button', { name: /browse/i }))
    fireEvent.click(
      await screen.findByRole('button', { name: /MyProject/ }),
    )
    // Navigating into a folder is an async fetch and "Add This Folder" writes the
    // path the picker ended up on, so wait for that state before confirming.
    await screen.findByText('C:\\Git\\MyProject')
    fireEvent.click(screen.getByRole('button', { name: /add this folder/i }))

    await waitFor(() =>
      expect(withinDialog().getByLabelText(/allowed folders/i)).toHaveValue('C:\\Git\\MyProject'),
    )
  })
})
