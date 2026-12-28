import { afterEach, describe, expect, it, vi } from 'vitest'
import { render, screen, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { FirstRunGuide } from './FirstRunGuide'
import { fetchEndpoints } from '../api/client'
import type { LlmEndpointResponse } from '../types/api'

vi.mock('../api/client', () => ({ fetchEndpoints: vi.fn() }))

afterEach(() => {
  vi.clearAllMocks()
})

function endpoint(overrides: Partial<LlmEndpointResponse> = {}): LlmEndpointResponse {
  return {
    id: 'e1',
    name: 'freellmapi',
    provider: 'OpenAiCompatible',
    baseUrl: 'http://localhost:8000/v1',
    hasApiKey: false,
    modelId: 'default',
    apiVersion: null,
    isDefault: true,
    createdAt: '2026-12-01T10:00:00Z',
    ...overrides,
  } as LlmEndpointResponse
}

function renderGuide(botCount = 2, roomCount = 1) {
  return render(
    <MemoryRouter>
      <FirstRunGuide botCount={botCount} roomCount={roomCount} />
    </MemoryRouter>,
  )
}

describe('FirstRunGuide', () => {
  it('renders nothing while endpoints load and when the lookup fails', async () => {
    vi.mocked(fetchEndpoints).mockReturnValue(new Promise(() => {}))
    const { container, unmount } = renderGuide()
    expect(container).toBeEmptyDOMElement()
    unmount()

    vi.mocked(fetchEndpoints).mockRejectedValue(new Error('down'))
    const second = renderGuide()
    await Promise.resolve()
    await Promise.resolve()
    expect(second.container).toBeEmptyDOMElement()
  })

  it('does not count the untouched seeded endpoint without a key as done', async () => {
    vi.mocked(fetchEndpoints).mockResolvedValue([endpoint()])
    renderGuide()

    expect(await screen.findByRole('heading', { name: /set up asterly/i })).toBeInTheDocument()
    const items = within(screen.getByRole('list', { name: /setup steps/i })).getAllByRole('listitem')
    expect(items).toHaveLength(4)
    expect(items[0]).toHaveTextContent(/to do/i)
    expect(items[0]).toHaveTextContent(/add an llm endpoint/i)
    expect(within(items[0]).getByRole('link')).toHaveAttribute('href', '/settings?tab=endpoints')
    expect(items[1]).toHaveTextContent(/done/i)
    expect(within(items[1]).getByRole('link')).toHaveAttribute('href', '/settings?tab=bots')
    expect(items[2]).toHaveTextContent(/done/i)
    expect(within(items[2]).getByRole('link')).toHaveAttribute('href', '/settings?tab=rooms')
    expect(items[3]).toHaveTextContent(/to do/i)
    expect(items[3]).toHaveTextContent(/send a message/i)
  })

  it('shows bot and room steps as to do when there are none', async () => {
    vi.mocked(fetchEndpoints).mockResolvedValue([endpoint({ hasApiKey: true })])
    renderGuide(0, 0)

    const items = within(await screen.findByRole('list', { name: /setup steps/i })).getAllByRole('listitem')
    expect(items[0]).toHaveTextContent(/done/i)
    expect(items[1]).toHaveTextContent(/to do/i)
    expect(items[2]).toHaveTextContent(/to do/i)
  })

  it('counts a keyless endpoint the user configured themselves as done', async () => {
    vi.mocked(fetchEndpoints).mockResolvedValue([endpoint({ name: 'ollama', baseUrl: 'http://localhost:11434/v1' })])
    renderGuide(0, 1)

    const items = within(await screen.findByRole('list', { name: /setup steps/i })).getAllByRole('listitem')
    expect(items[0]).toHaveTextContent(/done/i)
  })

  it('does not count an endpoint whose key cannot be decrypted', async () => {
    vi.mocked(fetchEndpoints).mockResolvedValue([endpoint({ name: 'prod', baseUrl: 'https://api.example.com/v1', hasApiKey: true, secretUnreadable: true })])
    renderGuide()

    const items = within(await screen.findByRole('list', { name: /setup steps/i })).getAllByRole('listitem')
    expect(items[0]).toHaveTextContent(/to do/i)
  })

  it('disappears when setup is complete', async () => {
    vi.mocked(fetchEndpoints).mockResolvedValue([endpoint({ hasApiKey: true })])
    const { container } = renderGuide(2, 1)
    await vi.waitFor(() => expect(fetchEndpoints).toHaveBeenCalled())
    await Promise.resolve()
    await Promise.resolve()
    expect(container).toBeEmptyDOMElement()
  })
})
