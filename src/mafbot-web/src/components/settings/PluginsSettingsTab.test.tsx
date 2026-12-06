import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { PluginsSettingsTab } from './PluginsSettingsTab'
import { testPlugin } from '../../api/client'
import type { BotResponse, PluginResponse } from '../../types/api'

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
