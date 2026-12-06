import { describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import { EndpointsSettingsTab } from './EndpointsSettingsTab'
import type { LlmEndpointResponse } from '../../types/api'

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
