import { describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import { EndpointsSettingsTab } from './EndpointsSettingsTab'
import { BotsSettingsTab } from './BotsSettingsTab'
import { PluginsSettingsTab } from './PluginsSettingsTab'
import type { BotResponse, LlmEndpointResponse, PluginResponse } from '../../types/api'

vi.mock('../../api/client', () => ({
  createEndpoint: vi.fn(),
  deleteEndpoint: vi.fn(),
  discoverEndpointModels: vi.fn(),
  updateEndpoint: vi.fn(),
  createBot: vi.fn(),
  deleteBot: vi.fn(),
  updateBot: vi.fn(),
  createPlugin: vi.fn(),
  deletePlugin: vi.fn(),
  testPlugin: vi.fn(),
  updatePlugin: vi.fn(),
}))

const endpoint: LlmEndpointResponse = {
  id: 'ep-1',
  name: 'moved-ep',
  provider: 'OpenAiCompatible',
  baseUrl: 'https://llm.example.com/v1',
  hasApiKey: false,
  modelId: 'm1',
  apiVersion: null,
  isDefault: false,
  createdAt: '2026-11-30T10:00:00Z',
  secretUnreadable: true,
}

const bot: BotResponse = {
  id: 'bot-1',
  name: 'MovedBot',
  roleDescription: 'role',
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
  createdAt: '2026-11-30T10:00:00Z',
  secretUnreadable: true,
}

const plugin: PluginResponse = {
  id: 'pl-1',
  name: 'MovedPlugin',
  kind: 'builtin:github',
  endpointOrCommand: 'https://api.github.com',
  isEnabled: true,
  configJson: '{"owner":"acme","token":"***"}',
  createdAt: '2026-11-30T10:00:00Z',
  secretUnreadable: true,
}

describe('unreadable secrets', () => {
  it('asks to re-enter the endpoint API key', () => {
    render(<EndpointsSettingsTab endpoints={[endpoint]} onEndpointsChange={vi.fn()} />)
    expect(screen.getByText(/re-enter api key/i)).toBeInTheDocument()
    expect(screen.queryByText(/api key set/i)).not.toBeInTheDocument()
  })

  it('asks to re-enter the bot API key override', () => {
    render(<BotsSettingsTab bots={[bot]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />)
    expect(screen.getByText(/re-enter api key/i)).toBeInTheDocument()
  })

  it('asks to re-enter the plugin secrets', () => {
    render(<PluginsSettingsTab plugins={[plugin]} onPluginsChange={vi.fn()} />)
    expect(screen.getByText(/re-enter/i)).toBeInTheDocument()
  })

  it('flags a plugin whose webhook or password is empty, as after a restore without secrets (issue 393)', () => {
    render(<PluginsSettingsTab plugins={[{ ...plugin, secretUnreadable: false, kind: 'builtin:notifier', endpointOrCommand: '', secretMissing: true }]} onPluginsChange={vi.fn()} />)
    expect(screen.getByText('Missing secret: enter it again')).toBeInTheDocument()
  })

  it('shows nothing when secrets are readable', () => {
    render(<EndpointsSettingsTab endpoints={[{ ...endpoint, secretUnreadable: false, hasApiKey: true }]} onEndpointsChange={vi.fn()} />)
    expect(screen.queryByText(/re-enter api key/i)).not.toBeInTheDocument()
  })
})
