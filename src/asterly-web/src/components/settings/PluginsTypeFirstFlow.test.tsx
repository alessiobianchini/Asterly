import { useState } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { PluginsSettingsTab } from './PluginsSettingsTab'
import { BotsSettingsTab } from './BotsSettingsTab'
import { ApiError, createPlugin, updatePlugin } from '../../api/client'
import type { BotResponse, PluginResponse } from '../../types/api'

vi.mock('../../api/client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/client')>()
  return {
    ...actual,
    createPlugin: vi.fn(),
    updatePlugin: vi.fn(),
    deletePlugin: vi.fn(),
    testPlugin: vi.fn(),
    fetchBotSkills: vi.fn(async () => ({ skills: [], profiles: [], licenseNotice: '' })),
  }
})

afterEach(() => vi.clearAllMocks())

const plugin = (over: Partial<PluginResponse> = {}): PluginResponse => ({
  id: 'pl-1',
  name: 'GitHub Asterly',
  kind: 'builtin:github',
  endpointOrCommand: 'https://api.github.com',
  isEnabled: true,
  configJson: '{}',
  createdAt: '2026-12-01T10:00:00Z',
  ...over,
})

const bot = (over: Partial<BotResponse> = {}): BotResponse => ({
  id: 'b-1',
  name: 'Coder',
  roleDescription: 'r',
  systemPrompt: 'p',
  isEnabled: true,
  avatarIcon: 'Bot',
  avatarColor: '#6366f1',
  llmEndpointId: null,
  baseUrlOverride: null,
  hasApiKeyOverride: false,
  modelIdOverride: null,
  approvalPolicy: 'None',
  pluginBindingsJson: '[]',
  mcpServerIdsJson: '[]',
  createdAt: '2026-12-01T10:00:00Z',
  ...over,
})

function dialog() {
  return within(screen.getByRole('dialog'))
}

// The create trigger is "Add Plugin" today and becomes "New plugin" with the #192
// naming pass; accepting both keeps this file valid before and after that change.
function openCreateDialog() {
  fireEvent.click(screen.getByRole('button', { name: /new plugin|add plugin/i }))
  return dialog()
}

function chooseType(name: RegExp) {
  fireEvent.click(within(screen.getByRole('radiogroup', { name: 'Plugin type' })).getByRole('radio', { name }))
}

describe('Plugins tab lists configured plugins only', () => {
  it('renders an empty state and no built-in template rows when nothing is configured', () => {
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />)

    for (const template of ['GitHub', 'Jira', 'AzureDevOps', 'CliAgent', 'LocalTerminal', 'WebSearch']) {
      expect(screen.queryByRole('button', { name: `Edit ${template}` })).not.toBeInTheDocument()
    }
    expect(screen.getByText(/no plugins|register a plugin|add a plugin/i)).toBeInTheDocument()
  })

  it('keeps a disabled configured plugin in the list with a distinguishable status', () => {
    render(<PluginsSettingsTab plugins={[plugin({ isEnabled: false })]} bots={[]} onPluginsChange={vi.fn()} />)

    expect(screen.getByRole('img', { name: 'Disabled' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Edit GitHub Asterly' })).toBeInTheDocument()
  })
})

describe('Type-first New plugin dialog', () => {
  it('asks for the plugin type before any plugin field', () => {
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />)

    openCreateDialog()

    expect(screen.getByRole('radiogroup', { name: 'Plugin type' })).toBeInTheDocument()
    // The type is still undecided, so no name and no type-specific field may be shown.
    expect(dialog().queryByLabelText('Plugin Name')).not.toBeInTheDocument()
    expect(dialog().queryByLabelText('GitHub Owner')).not.toBeInTheDocument()
  })

  it('reveals the required name and the type-specific fields once a type is picked', () => {
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />)

    openCreateDialog()
    chooseType(/^GitHub$/)

    const name = dialog().getByLabelText('Plugin Name')
    expect(name).toBeRequired()
    expect(dialog().getByLabelText('GitHub Owner')).toBeInTheDocument()
  })

  it('lets the user go back to the chooser without losing the typed draft', () => {
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />)

    openCreateDialog()
    chooseType(/^GitHub$/)
    const name = dialog().getByLabelText('Plugin Name')
    fireEvent.change(name, { target: { value: 'my-github' } })

    fireEvent.click(dialog().getByRole('button', { name: 'Change type' }))

    expect(screen.getByRole('radiogroup', { name: 'Plugin type' })).toBeInTheDocument()
    // Going back is a correction, not a reset: what the user typed stays.
    expect(dialog().queryByLabelText('GitHub Owner')).not.toBeInTheDocument()
    chooseType(/^GitHub$/)
    expect(dialog().getByLabelText('Plugin Name')).toHaveValue('my-github')
  })

  it('keeps create unavailable until a type exists and explains why', () => {
    render(<PluginsSettingsTab plugins={[]} bots={[]} onPluginsChange={vi.fn()} />)

    openCreateDialog()
    const create = dialog().getByRole('button', { name: /create plugin/i })
    expect(create).toBeDisabled()
    expect(create).toHaveAccessibleDescription('Choose a plugin type to continue.')

    chooseType(/^GitHub$/)
    expect(dialog().getByRole('button', { name: /create plugin/i })).toBeEnabled()
  })

  it('creates two plugins of the same kind under their own names', async () => {
    vi.mocked(createPlugin)
      .mockResolvedValueOnce(plugin({ id: 'pl-1', name: 'GitHub Asterly' }))
      .mockResolvedValueOnce(plugin({ id: 'pl-2', name: 'GitHub Other', endpointOrCommand: 'https://github.example.com' }))
    // The tab is controlled: the parent owns the list, so the harness plays the parent.
    function Harness() {
      const [plugins, setPlugins] = useState<PluginResponse[]>([])
      return <PluginsSettingsTab plugins={plugins} bots={[]} onPluginsChange={setPlugins} />
    }
    render(<Harness />)

    for (const name of ['GitHub Asterly', 'GitHub Other']) {
      openCreateDialog()
      chooseType(/^GitHub$/)
      fireEvent.change(dialog().getByLabelText('Plugin Name'), { target: { value: name } })
      fireEvent.click(dialog().getByRole('button', { name: /create plugin/i }))
      await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    }

    expect(vi.mocked(createPlugin).mock.calls.map(([payload]) => [payload.name, payload.kind])).toEqual([
      ['GitHub Asterly', 'builtin:github'],
      ['GitHub Other', 'builtin:github'],
    ])
    // Both instances of the same kind are listed independently.
    expect(screen.getByRole('button', { name: 'Edit GitHub Asterly' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Edit GitHub Other' })).toBeInTheDocument()
  })

  it('keeps the dialog open on a server 409 for a duplicate name, preserving the draft', async () => {
    vi.mocked(createPlugin).mockRejectedValue(new ApiError("A plugin named 'GitHub Asterly' already exists.", 409))
    render(<PluginsSettingsTab plugins={[plugin()]} bots={[]} onPluginsChange={vi.fn()} />)

    openCreateDialog()
    chooseType(/^GitHub$/)
    fireEvent.change(dialog().getByLabelText('Plugin Name'), { target: { value: 'github asterly' } })
    fireEvent.click(dialog().getByRole('button', { name: /create plugin/i }))

    await waitFor(() => expect(dialog().getByRole('alert')).toBeInTheDocument())
    expect(screen.getByRole('dialog')).toBeInTheDocument()
    expect(dialog().getByRole('alert')).toHaveTextContent('already exists')
    expect(dialog().getByLabelText('Plugin Name')).toHaveValue('github asterly')
  })

  it('editing an existing plugin keeps its type and does not offer the chooser again', () => {
    vi.mocked(updatePlugin).mockResolvedValue(plugin())
    render(<PluginsSettingsTab plugins={[plugin()]} bots={[]} onPluginsChange={vi.fn()} />)

    fireEvent.click(screen.getByRole('button', { name: 'Edit GitHub Asterly' }))

    expect(screen.getByRole('dialog')).toHaveAccessibleName('Edit GitHub Asterly')
    expect(dialog().queryByRole('radiogroup', { name: 'Plugin type' })).not.toBeInTheDocument()
    expect(dialog().getByLabelText('Plugin Name')).toHaveValue('GitHub Asterly')
  })
})

describe('Bot editor plugin picker', () => {
  it('offers only configured plugins, by name with a type badge', () => {
    render(
      <BotsSettingsTab
        bots={[]}
        endpoints={[]}
        plugins={[plugin(), plugin({ id: 'pl-2', name: 'GitHub Other' })]}
        onBotsChange={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: /new bot/i }))

    expect(dialog().getByRole('checkbox', { name: 'Assign plugin GitHub Asterly' })).toBeInTheDocument()
    expect(dialog().getByRole('checkbox', { name: 'Assign plugin GitHub Other' })).toBeInTheDocument()
    // An unconfigured built-in kind must not be offered as if it were a plugin.
    expect(dialog().queryByRole('checkbox', { name: 'Assign plugin Jira' })).not.toBeInTheDocument()
    expect(dialog().getAllByText('builtin:github').length).toBeGreaterThanOrEqual(2)
  })

  it('toggles two plugins of the same kind independently', () => {
    render(
      <BotsSettingsTab
        bots={[bot({ pluginBindingsJson: JSON.stringify(['pl-2']) })]}
        endpoints={[]}
        plugins={[plugin(), plugin({ id: 'pl-2', name: 'GitHub Other' })]}
        onBotsChange={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: /^Edit Coder$/ }))
    const first = dialog().getByRole('checkbox', { name: 'Assign plugin GitHub Asterly' })
    const second = dialog().getByRole('checkbox', { name: 'Assign plugin GitHub Other' })

    expect(first).not.toBeChecked()
    expect(second).toBeChecked()

    fireEvent.click(first)
    expect(first).toBeChecked()
    expect(second).toBeChecked()

    fireEvent.click(second)
    expect(second).not.toBeChecked()
    expect(first).toBeChecked()
  })
})
