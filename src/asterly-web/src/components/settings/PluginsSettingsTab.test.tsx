import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { PluginsSettingsTab } from './PluginsSettingsTab'
import { createPlugin, deletePlugin, fetchAppSettings, testPlugin, updatePlugin } from '../../api/client'
import type { AppSettings, BotResponse, PluginResponse } from '../../types/api'
import { ConfirmProvider } from '../ui/ConfirmDialog/ConfirmDialog'

vi.mock('../../api/client', () => ({
  createPlugin: vi.fn(),
  deletePlugin: vi.fn(),
  fetchAppSettings: vi.fn(async () => appSettings()),
  testPlugin: vi.fn(),
  updatePlugin: vi.fn(),
}))

/**
 * The managed-state answer for these cases (#930). An unlocked install is the default: `mcpAllowedCommands` stays
 * null, which must keep the endpoint field completely quiet.
 */
function appSettings(over: Partial<AppSettings> = {}): AppSettings {
  return {
    keepAwakeEnabled: false,
    automationEnabled: false,
    lockedKeys: [],
    approvalEffectiveMinimumPolicy: null,
    mcpAllowedCommands: null,
    ...over,
  } as AppSettings
}

const MCP_LOCK = ['Plugins:Mcp:AllowedCommands']

afterEach(() => vi.clearAllMocks())

const plugin = (over: Partial<PluginResponse> = {}): PluginResponse => ({
  id: 'pl-1',
  name: 'github',
  kind: 'builtin:github',
  endpointOrCommand: '',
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
  pluginBindingsJson: '["pl-1"]',
  mcpServerIdsJson: '[]',
  createdAt: '2026-12-01T10:00:00Z',
  ...over,
})

describe('PluginsSettingsTab status', () => {
  it('marks an untested plugin, then reflects the test result', async () => {
    vi.mocked(testPlugin).mockResolvedValue({ ok: false, message: 'Connection refused' })
    render(<PluginsSettingsTab plugins={[plugin()]} onPluginsChange={vi.fn()} />)

    expect(screen.getByRole('img', { name: 'Not tested' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Test github' }))

    expect(await screen.findByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    expect(screen.getByText('Connection refused')).toBeInTheDocument()
  })

  // #954: the failing-plugin warning is derived only from this session's `testResults`, so a plugin that failed its
  // last test reads as "Not tested" the moment the page is reloaded, while the bot that depends on it is still
  // enabled. Remounting - which is what a reload does to this component - must keep saying what it last learned.
  it('remembers a failed test across a reload, dot and warning together', async () => {
    vi.mocked(testPlugin).mockResolvedValue({ ok: false, message: 'Connection refused' })
    const plugins = [plugin()]
    const bots = [bot()]

    const first = render(<PluginsSettingsTab plugins={plugins} onPluginsChange={vi.fn()} bots={bots} />)
    fireEvent.click(first.getByRole('button', { name: 'Test github' }))
    expect(await first.findByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    first.unmount()

    // The reload: the same props, and no test run in this session.
    render(<PluginsSettingsTab plugins={plugins} onPluginsChange={vi.fn()} bots={bots} />)

    expect(screen.getByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    expect(screen.queryByRole('img', { name: 'Not tested' })).not.toBeInTheDocument()
    // AC2: the dot and the sentence are one fact, so both must survive, not just the dot.
    expect(
      screen.getByText(/This plugin failed its last test, but 1 enabled bot uses it: Coder\./),
    ).toBeInTheDocument()
  })

  // #959: the dot's text is identical whether this visit ran the test or the browser only remembers it, so a
  // remembered failure must be disclosed as remembered - visibly, not only in a tooltip nobody opens.
  it('says a reloaded failure was remembered, not observed in this visit', () => {
    localStorage.clear()
    localStorage.setItem('plugin-test-outcome-pl-remembered', '0')

    render(<PluginsSettingsTab plugins={[plugin({ id: 'pl-remembered' })]} onPluginsChange={vi.fn()} />)

    expect(screen.getByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    expect(screen.getByText(/Remembered from an earlier visit to this address/)).toBeInTheDocument()
    expect(screen.getByRole('img', { name: 'Last test failed' }).getAttribute('title')).toMatch(
      /Remembered from an earlier visit to this address/,
    )
  })

  // #961 review: the disclosure used to be gated on the plugin having no dependent bots, i.e. suppressed exactly
  // when a remembered failure matters most. A remembered failure on a bound plugin must still say so.
  it('discloses a remembered failure even when an enabled bot depends on the plugin', () => {
    localStorage.clear()
    localStorage.setItem('plugin-test-outcome-pl-1', '0')

    render(<PluginsSettingsTab plugins={[plugin()]} bots={[bot()]} onPluginsChange={vi.fn()} />)

    expect(screen.getByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    expect(screen.getByText(/failed its last test, but 1 enabled bot uses it/)).toBeInTheDocument()
    expect(screen.getByText(/Remembered from an earlier visit to this address/)).toBeInTheDocument()
  })

  // The other half of #959: a test that ran here must not be hedged as stale hearsay.
  it('does not call a failure remembered when this visit observed it', async () => {
    localStorage.clear()
    vi.mocked(testPlugin).mockResolvedValue({ ok: false, message: 'Connection refused' })

    render(<PluginsSettingsTab plugins={[plugin({ id: 'pl-in-session' })]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Test github' }))
    expect(await screen.findByRole('img', { name: 'Last test failed' })).toBeInTheDocument()

    expect(screen.queryByText(/Remembered from an earlier visit/)).not.toBeInTheDocument()
    expect(screen.getByRole('img', { name: 'Last test failed' }).getAttribute('title')).not.toMatch(
      /Remembered from an earlier visit/,
    )
  })

  // #954 AC3: a persisted failure must not out-rank the plugin's own state. `PluginStatusDot` puts `!isEnabled`
  // first (`PluginsSettingsTab.tsx:166-167`); once the result is stored rather than session-only, a disabled
  // plugin has to keep reading "Disabled" instead of inheriting an old red dot.
  it('keeps a disabled plugin reading as disabled after a reloaded failure', async () => {
    localStorage.clear()
    vi.mocked(testPlugin).mockResolvedValue({ ok: false, message: 'Connection refused' })
    const plugins = [plugin()]
    const bots = [bot()]

    const first = render(<PluginsSettingsTab plugins={plugins} onPluginsChange={vi.fn()} bots={bots} />)
    fireEvent.click(first.getByRole('button', { name: 'Test github' }))
    expect(await first.findByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    first.unmount()

    render(
      <PluginsSettingsTab plugins={[plugin({ isEnabled: false })]} onPluginsChange={vi.fn()} bots={bots} />,
    )

    expect(screen.getByRole('img', { name: 'Disabled' })).toBeInTheDocument()
    expect(screen.queryByRole('img', { name: 'Last test failed' })).not.toBeInTheDocument()
  })

  // #954: the stored outcome is keyed by plugin id, so deleting the plugin has to forget it - otherwise the record of
  // a plugin that no longer exists outlives it in this browser and resurfaces on any later id collision.
  it('forgets the stored outcome when the plugin is deleted', async () => {
    vi.mocked(testPlugin).mockResolvedValue({ ok: false, message: 'Connection refused' })
    vi.mocked(deletePlugin).mockResolvedValue(undefined)

    const view = render(
      <ConfirmProvider>
        <PluginsSettingsTab plugins={[plugin()]} onPluginsChange={vi.fn()} />
      </ConfirmProvider>,
    )
    fireEvent.click(view.getByRole('button', { name: 'Test github' }))
    expect(await view.findByRole('img', { name: 'Last test failed' })).toBeInTheDocument()
    expect(localStorage.getItem('plugin-test-outcome-pl-1')).toBe('0')

    fireEvent.click(view.getByRole('button', { name: 'Delete github' }))
    const dialog = await view.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete plugin' }))
    await vi.waitFor(() => expect(deletePlugin).toHaveBeenCalledWith('pl-1'))

    expect(localStorage.getItem('plugin-test-outcome-pl-1')).toBeNull()
  })

  it('shows a disabled plugin as disabled', () => {
    render(<PluginsSettingsTab plugins={[plugin({ isEnabled: false })]} onPluginsChange={vi.fn()} />)

    expect(screen.getByRole('img', { name: 'Disabled' })).toBeInTheDocument()
  })

  it('warns when an enabled bot depends on a disabled plugin', () => {
    render(<PluginsSettingsTab plugins={[plugin({ isEnabled: false })]} bots={[bot()]} onPluginsChange={vi.fn()} />)

    expect(screen.getByRole('status')).toHaveTextContent('This plugin is disabled, but 1 enabled bot uses it: Coder.')
  })

  it('matches bindings by plugin name and ignores disabled bots', () => {
    render(
      <PluginsSettingsTab
        plugins={[plugin({ isEnabled: false })]}
        bots={[bot({ pluginBindingsJson: '[]', mcpServerIdsJson: '["github"]' }), bot({ id: 'b-2', name: 'Off', isEnabled: false })]}
        onPluginsChange={vi.fn()}
      />,
    )

    expect(screen.getByRole('status')).toHaveTextContent(/1 enabled bot.*Coder/)
    expect(screen.getByRole('status')).not.toHaveTextContent('Off')
  })

  it('does not warn for a healthy plugin', () => {
    render(<PluginsSettingsTab plugins={[plugin()]} bots={[bot()]} onPluginsChange={vi.fn()} />)

    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })
})

describe('PluginsSettingsTab secrets in the Config JSON view', () => {
  const secret = 'ghp_typedSecret0123456789abcdef'

  const openGitHubEditor = () => {
    const github = plugin({ configJson: '{"owner":"acme","repo":"app","token":"***"}' })
    vi.mocked(updatePlugin).mockResolvedValue(github)
    render(<PluginsSettingsTab plugins={[github]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit github' }))
    return screen.getByLabelText('Config JSON') as HTMLTextAreaElement
  }

  const typeToken = (value: string) =>
    fireEvent.change(document.getElementById('gh-token') as HTMLInputElement, { target: { value } })

  it('does not echo a typed token into the Config JSON textarea', () => {
    const textarea = openGitHubEditor()

    typeToken(secret)

    expect(textarea.value).not.toContain(secret)
    expect(textarea.value).toContain('"token": "***"')
    expect((document.getElementById('gh-token') as HTMLInputElement).value).toBe(secret)
  })

  it('saves the typed token even though the textarea shows it masked', async () => {
    openGitHubEditor()
    typeToken(secret)

    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    const payload = vi.mocked(updatePlugin).mock.calls[0][1]
    expect(JSON.parse(payload.configJson ?? '{}').token).toBe(secret)
  })

  it('keeps the stored token when the token field is not touched', async () => {
    openGitHubEditor()

    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    expect(JSON.parse(vi.mocked(updatePlugin).mock.calls[0][1].configJson ?? '{}').token).toBe('***')
  })

  it('keeps a typed token when other JSON in the textarea is edited by hand', async () => {
    const textarea = openGitHubEditor()
    typeToken(secret)

    fireEvent.change(textarea, { target: { value: textarea.value.replace('"acme"', '"other"') } })
    expect(textarea.value).not.toContain(secret)
    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    const saved = JSON.parse(vi.mocked(updatePlugin).mock.calls[0][1].configJson ?? '{}')
    expect(saved.owner).toBe('other')
    expect(saved.token).toBe(secret)
  })
})

// Issue 717: the action resolves at answer time, so the write-back must use the current
// list. A plugin created in another window while the dialog was open must survive.
describe('plugin delete against a list refreshed while the dialog is open (issue 717)', () => {
  it('writes back the refreshed list instead of the one from the render that opened the dialog', async () => {
    vi.mocked(deletePlugin).mockResolvedValue(undefined)
    const onPluginsChange = vi.fn()
    const opened = [plugin({ id: 'pl-1', name: 'github' }), plugin({ id: 'pl-2', name: 'jira' })]
    const { rerender } = render(
      <ConfirmProvider>
        <PluginsSettingsTab plugins={opened} onPluginsChange={onPluginsChange} />
      </ConfirmProvider>,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Delete github' }))
    const dialog = await screen.findByRole('alertdialog')

    // Another window deleted `jira` and added `sentry` while this dialog was open.
    rerender(
      <ConfirmProvider>
        <PluginsSettingsTab
          plugins={[plugin({ id: 'pl-1', name: 'github' }), plugin({ id: 'pl-3', name: 'sentry' })]}
          onPluginsChange={onPluginsChange}
        />
      </ConfirmProvider>,
    )

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete plugin' }))
    await vi.waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(deletePlugin).toHaveBeenCalledWith('pl-1')
    expect(onPluginsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'pl-3' })])
  })
})

// Issue 731: the dialog lists the enabled bots that lose this plugin. If that set changed
// before the user answered, the delete still happens but the list is reported, because the
// names in the dialog were not the bots that actually lost it.
describe('plugin delete versus bound bots changed while the dialog is open (issue 731)', () => {
  const boundBots = (entries: [string, string][]): BotResponse[] =>
    entries.map(([id, name]) => bot({ id, name }))

  const tab = (bots: BotResponse[]) => (
    <ConfirmProvider>
      <PluginsSettingsTab
        plugins={[plugin({ id: 'pl-1', name: 'github' })]}
        bots={bots}
        onPluginsChange={vi.fn()}
      />
    </ConfirmProvider>
  )

  const openDeleteDialog = async () => {
    vi.mocked(deletePlugin).mockResolvedValue(undefined)
    fireEvent.click(screen.getByRole('button', { name: 'Delete github' }))
    return screen.findByRole('alertdialog')
  }

  it('names both bound bots and reports nothing when neither changed', async () => {
    render(tab(boundBots([['b-1', 'Coder'], ['b-2', 'Sweeper']])))
    const dialog = await openDeleteDialog()
    expect(within(dialog).getByText(/enabled bots are bound to it/)).toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete plugin' }))
    await vi.waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(screen.queryByText(/deleted elsewhere/)).not.toBeInTheDocument()
    expect(screen.queryByText(/after this dialog opened/)).not.toBeInTheDocument()
  })

  it('reports a bot that was deleted elsewhere while the dialog was open', async () => {
    const { rerender } = render(tab(boundBots([['b-1', 'Coder'], ['b-2', 'Sweeper']])))
    const dialog = await openDeleteDialog()
    expect(within(dialog).getByText(/enabled bots are bound to it/)).toBeInTheDocument()

    // Another window deleted Sweeper after this dialog was built.
    rerender(tab(boundBots([['b-1', 'Coder']])))
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete plugin' }))
    await vi.waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(screen.getByText(/1 of the 2 bots named had already been deleted elsewhere/)).toBeInTheDocument()
  })

  it('reports a bot bound to the plugin after the dialog opened', async () => {
    const { rerender } = render(tab(boundBots([['b-1', 'Coder']])))
    const dialog = await openDeleteDialog()

    rerender(tab(boundBots([['b-1', 'Coder'], ['b-2', 'Sweeper']])))
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete plugin' }))
    await vi.waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(screen.getByText(/1 more bot was bound to it after this dialog opened/)).toBeInTheDocument()
  })
})

// Issue 930: the plugin editor must say that a command the organization's MCP allowlist excludes will be refused,
// before the user fills in the whole form - and must stay silent about a save the server would have accepted.
describe('PluginsSettingsTab against the managed MCP allowlist (issue 930)', () => {
  const REFUSAL = /not in your organization.s allowed list/

  const mcpPlugin = (over: Partial<PluginResponse> = {}) =>
    plugin({ id: 'pl-mcp', name: 'fetch-mcp', kind: 'MCP', endpointOrCommand: 'npx @acme/server', ...over })

  /** Opens the editor for one MCP plugin and returns the field the policy checks. */
  async function openMcpEditor(settings: Partial<AppSettings>, over: Partial<PluginResponse> = {}) {
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(appSettings(settings))
    render(<PluginsSettingsTab plugins={[mcpPlugin(over)]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit fetch-mcp' }))
    const endpoint = await screen.findByLabelText(/Endpoint or Command/i)
    await vi.waitFor(() => expect(endpoint).toBeInTheDocument())
    return endpoint as HTMLInputElement
  }

  const typeCommand = (input: HTMLInputElement, value: string) =>
    fireEvent.change(input, { target: { value } })

  it('states the allowed commands as a hint while typing, without a refusal', async () => {
    const endpoint = await openMcpEditor({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['npx', 'node'] })

    typeCommand(endpoint, 'np')

    expect(screen.getByText(/Your organization allows: npx, node/)).toBeInTheDocument()
    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
    expect(endpoint).not.toBeInvalid()
  })

  it('warns once the value settles on blur, and names the field as invalid', async () => {
    const endpoint = await openMcpEditor({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['node'] })

    typeCommand(endpoint, 'npx @acme/server')
    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()

    fireEvent.blur(endpoint)

    expect(screen.getByText(REFUSAL)).toBeInTheDocument()
    expect(endpoint).toBeInvalid()
    expect(endpoint).toHaveAccessibleDescription(/not in your organization.s allowed list/)
  })

  it('stays silent for a command the allowlist covers', async () => {
    const endpoint = await openMcpEditor({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['npx'] })

    typeCommand(endpoint, 'npx @acme/server')
    fireEvent.blur(endpoint)

    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
    expect(endpoint).not.toBeInvalid()
  })

  it('accepts an absolute http URL even when no command is allowed', async () => {
    const endpoint = await openMcpEditor({ lockedKeys: MCP_LOCK, mcpAllowedCommands: [] }, { endpointOrCommand: '' })

    typeCommand(endpoint, 'https://mcp.example.com/sse')
    fireEvent.blur(endpoint)

    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
    expect(screen.getByText(/No MCP commands are allowed/)).toBeInTheDocument()
  })

  it('stops the save locally and focuses the field instead of posting a refused command', async () => {
    const endpoint = await openMcpEditor({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['node'] })

    typeCommand(endpoint, 'npx @acme/server')
    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/was not saved/)
    expect(updatePlugin).not.toHaveBeenCalled()
    expect(document.getElementById('plugin-endpoint')).toHaveFocus()
  })

  it('saves a command the allowlist covers without warning', async () => {
    vi.mocked(updatePlugin).mockResolvedValue(mcpPlugin())
    const endpoint = await openMcpEditor({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['npx'] })

    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    expect(endpoint.value).toBe('npx @acme/server')
    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
  })

  it('does not apply the command policy to a non-MCP kind', async () => {
    vi.mocked(updatePlugin).mockImplementation(async (_id, payload) =>
      plugin({
        name: payload.name,
        kind: payload.kind ?? undefined,
        endpointOrCommand: payload.endpointOrCommand ?? undefined,
        isEnabled: payload.isEnabled ?? undefined,
        configJson: payload.configJson ?? undefined,
      }),
    )
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(
      appSettings({ lockedKeys: MCP_LOCK, mcpAllowedCommands: [] }),
    )
    render(<PluginsSettingsTab plugins={[plugin({ kind: 'builtin:cli-agent', endpointOrCommand: 'claude' })]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit github' }))

    await vi.waitFor(async () => expect(await screen.findByRole('button', { name: 'Save Plugin' })).toBeInTheDocument())
    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
  })

  it('says the managed state is still being checked instead of reading as unrestricted', async () => {
    let resolveSettings: (value: AppSettings) => void = () => {}
    vi.mocked(fetchAppSettings).mockImplementationOnce(
      () => new Promise<AppSettings>((resolve) => { resolveSettings = resolve }),
    )
    render(<PluginsSettingsTab plugins={[mcpPlugin()]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit fetch-mcp' }))

    expect(await screen.findByText(/Checking which commands your organization allows/)).toBeInTheDocument()
    expect(screen.queryByText('Managed')).not.toBeInTheDocument()

    await act(async () => {
      resolveSettings(appSettings({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['node'] }))
    })

    expect(await screen.findByText('Managed')).toBeInTheDocument()
    expect(screen.queryByText(/Checking which commands your organization allows/)).not.toBeInTheDocument()
  })

  it('says the managed state is unavailable rather than implying the field is free, and recovers on retry', async () => {
    vi.mocked(fetchAppSettings).mockRejectedValueOnce(new Error('Settings unavailable'))
    render(<PluginsSettingsTab plugins={[mcpPlugin()]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit fetch-mcp' }))

    expect(await screen.findByText(/Managed state unavailable/)).toBeInTheDocument()
    expect(screen.queryByText('Managed')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /retry/i }))

    await vi.waitFor(() => expect(screen.queryByText(/Managed state unavailable/)).not.toBeInTheDocument())
  })

  it('keeps the endpoint field quiet when the install locks nothing', async () => {
    const endpoint = await openMcpEditor({ lockedKeys: [], mcpAllowedCommands: null })

    typeCommand(endpoint, 'anything-at-all')
    fireEvent.blur(endpoint)

    expect(screen.queryByText('Managed')).not.toBeInTheDocument()
    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
    expect(endpoint).not.toBeInvalid()
    // An unlocked install still sends the value, so the field must not be described by an empty container.
    expect(endpoint).not.toHaveAttribute('aria-describedby')
  })

  it('marks a stored command the allowlist no longer covers, in the list row', async () => {
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(appSettings({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['node'] }))
    render(<PluginsSettingsTab plugins={[mcpPlugin()]} onPluginsChange={vi.fn()} />)

    expect(await screen.findByText(/saving this plugin would be refused/)).toBeInTheDocument()
  })

  it('creates a plugin through the type chooser without a spurious refusal', async () => {
    vi.mocked(createPlugin).mockResolvedValue(mcpPlugin())
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(
      appSettings({ lockedKeys: MCP_LOCK, mcpAllowedCommands: ['npx'] }),
    )
    render(<PluginsSettingsTab plugins={[]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /add plugin/i }))
    fireEvent.click(screen.getByRole('radio', { name: 'MCP' }))

    const endpoint = (await screen.findByLabelText(/Endpoint or Command/i)) as HTMLInputElement
    fireEvent.change(screen.getByLabelText(/Plugin Name/i), { target: { value: 'fetch-mcp' } })
    typeCommand(endpoint, 'npx @acme/server')
    fireEvent.click(screen.getByRole('button', { name: 'Create Plugin' }))

    await vi.waitFor(() => expect(createPlugin).toHaveBeenCalledTimes(1))
    expect(screen.queryByText(REFUSAL)).not.toBeInTheDocument()
  })
})

// Issue 942: on an install that also bounds where an MCP endpoint may point, the editor has to say so - and say it
// with the words of the rule that fired. The copy #941 shipped ("or an http or https endpoint URL") is good advice
// only while addresses are unbounded, so it must not be the sentence a private-URL refusal shows.
describe('PluginsSettingsTab against the managed MCP egress rule (issue 942)', () => {
  const EGRESS = /This endpoint addresses this machine or a private network/
  const EGRESS_LOCK = { lockedKeys: ['Plugins:Mcp:AllowedCommands'], mcpAllowedCommands: ['npx'], mcpEgressRestricted: true }

  const mcpPlugin = (over: Partial<PluginResponse> = {}) =>
    plugin({ id: 'pl-mcp', name: 'fetch-mcp', kind: 'MCP', endpointOrCommand: 'npx @acme/server', ...over })

  async function openEditor(settings: Partial<AppSettings>, over: Partial<PluginResponse> = {}) {
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(appSettings(settings))
    render(<PluginsSettingsTab plugins={[mcpPlugin(over)]} onPluginsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: 'Edit fetch-mcp' }))
    const endpoint = await screen.findByLabelText(/Endpoint or Command/i)
    await vi.waitFor(() => expect(endpoint).toBeInTheDocument())
    return endpoint as HTMLInputElement
  }

  it('conditions the typing hint on the egress answer instead of always offering a URL', async () => {
    const endpoint = await openEditor(EGRESS_LOCK)

    fireEvent.change(endpoint, { target: { value: 'http://19' } })

    expect(screen.getByText(/allowed unless it addresses this machine or a private network/)).toBeInTheDocument()
    expect(screen.queryByText(EGRESS)).not.toBeInTheDocument()
  })

  it('warns on a settled private endpoint with the address rule, not the command rule', async () => {
    const endpoint = await openEditor(EGRESS_LOCK)

    fireEvent.change(endpoint, { target: { value: 'http://192.168.1.5:9000/mcp' } })
    expect(screen.queryByText(EGRESS)).not.toBeInTheDocument()

    fireEvent.blur(endpoint)

    expect(screen.getByText(EGRESS)).toBeInTheDocument()
    expect(screen.queryByText(/not in your organization.s allowed list/)).not.toBeInTheDocument()
    expect(endpoint).toBeInvalid()
    expect(endpoint).toHaveAccessibleDescription(/private network/)
  })

  it('stops the save locally with the egress message and focuses the field', async () => {
    const endpoint = await openEditor(EGRESS_LOCK)

    fireEvent.change(endpoint, { target: { value: 'http://[::1]:9000/mcp' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    expect(await screen.findByRole('alert')).toHaveTextContent(/Enter a public URL/)
    expect(updatePlugin).not.toHaveBeenCalled()
    expect(document.getElementById('plugin-endpoint')).toHaveFocus()
  })

  it('still accepts a public endpoint while the command list is locked, so #941 advice holds', async () => {
    vi.mocked(updatePlugin).mockResolvedValue(mcpPlugin())
    const endpoint = await openEditor(EGRESS_LOCK)

    fireEvent.change(endpoint, { target: { value: 'https://mcp.example.com/mcp' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    expect(screen.queryByText(EGRESS)).not.toBeInTheDocument()
  })

  it('names the address rule on the stored row, which the command wording would misexplain', async () => {
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(appSettings(EGRESS_LOCK))
    render(<PluginsSettingsTab plugins={[mcpPlugin({ endpointOrCommand: 'http://10.1.2.3/mcp' })]} onPluginsChange={vi.fn()} />)

    expect(await screen.findByText(/Addresses this machine or a private network/)).toBeInTheDocument()
    expect(screen.queryByText(/Not in your organization.s allowed MCP commands/)).not.toBeInTheDocument()
  })

  it('leaves a loopback endpoint free when the install bounds commands only', async () => {
    vi.mocked(updatePlugin).mockResolvedValue(mcpPlugin())
    const endpoint = await openEditor({ lockedKeys: EGRESS_LOCK.lockedKeys, mcpAllowedCommands: ['npx'] })

    fireEvent.change(endpoint, { target: { value: 'http://localhost:9000/mcp' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save Plugin' }))

    await vi.waitFor(() => expect(updatePlugin).toHaveBeenCalledTimes(1))
    expect(screen.queryByText(EGRESS)).not.toBeInTheDocument()
  })
})
