import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { EndpointsSettingsTab } from './EndpointsSettingsTab'
import type { BotResponse, LlmEndpointResponse } from '../../types/api'

vi.mock('../../api/client', () => ({
  createEndpoint: vi.fn(),
  deleteEndpoint: vi.fn(),
  discoverEndpointModels: vi.fn(),
  updateEndpoint: vi.fn(),
}))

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

function renderRow(ep: LlmEndpointResponse) {
  render(<EndpointsSettingsTab endpoints={[ep]} onEndpointsChange={vi.fn()} />)
}

describe('endpoint key status', () => {
  it('shows that a key is set', () => {
    renderRow(endpoint())
    expect(screen.getByText('API Key Set')).toBeInTheDocument()
    expect(screen.queryByText('API key missing')).not.toBeInTheDocument()
  })

  it('flags a missing key on a provider that needs one', () => {
    renderRow(endpoint({ hasApiKey: false }))
    expect(screen.getByText('API key missing')).toBeInTheDocument()
  })

  it('does not flag a local server without a key', () => {
    renderRow(endpoint({ hasApiKey: false, baseUrl: 'http://localhost:1234/v1' }))
    expect(screen.queryByText('API key missing')).not.toBeInTheDocument()
  })

  it('does not flag a keyless provider', () => {
    renderRow(endpoint({ provider: 'Ollama', hasApiKey: false }))
    expect(screen.queryByText('API key missing')).not.toBeInTheDocument()
  })

  it('reports an unreadable key instead of a missing one', () => {
    renderRow(endpoint({ hasApiKey: false, secretUnreadable: true }))
    expect(screen.getByText(/re-enter api key/i)).toBeInTheDocument()
    expect(screen.queryByText('API key missing')).not.toBeInTheDocument()
  })
})

describe('endpoint delete confirmation', () => {
  it('names the bots that lose their endpoint and clears them locally after the delete', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const onBotsChange = vi.fn()
    const bot = { id: 'b1', name: 'Developer', llmEndpointId: 'e-1' } as BotResponse
    const other = { id: 'b2', name: 'Tester', llmEndpointId: 'e-2' } as BotResponse
    render(<EndpointsSettingsTab endpoints={[endpoint()]} onEndpointsChange={vi.fn()} bots={[bot, other]} onBotsChange={onBotsChange} />)

    fireEvent.click(screen.getByRole('button', { name: /delete/i }))

    expect(confirm.mock.calls[0][0]).toContain('Developer')
    expect(confirm.mock.calls[0][0]).not.toContain('Tester')
    await waitFor(() => expect(onBotsChange).toHaveBeenCalledWith([{ ...bot, llmEndpointId: null }, other]))
    confirm.mockRestore()
  })
})
