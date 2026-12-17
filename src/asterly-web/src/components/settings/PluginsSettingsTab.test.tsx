import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { PluginsSettingsTab } from './PluginsSettingsTab'
import { deletePlugin, testPlugin, updatePlugin } from '../../api/client'
import type { BotResponse, PluginResponse } from '../../types/api'
import { ConfirmProvider } from '../ui/ConfirmDialog/ConfirmDialog'

vi.mock('../../api/client', () => ({
  createPlugin: vi.fn(),
  deletePlugin: vi.fn(),
  testPlugin: vi.fn(),
  updatePlugin: vi.fn(),
}))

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
