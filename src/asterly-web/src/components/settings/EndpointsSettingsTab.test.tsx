import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { EndpointsSettingsTab } from './EndpointsSettingsTab'
import { createEndpoint, deleteEndpoint, discoverEndpointModels, updateEndpoint } from '../../api/client'
import type { BotResponse, LlmEndpointResponse } from '../../types/api'
import { ConfirmProvider } from '../ui/ConfirmDialog/ConfirmDialog'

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

  it.each([401, 403])('marks a key as rejected when model discovery returns upstream HTTP %s', async (status) => {
    vi.mocked(discoverEndpointModels).mockRejectedValue(
      Object.assign(new Error(`Upstream endpoint returned HTTP ${status}.`), { status: 502 }),
    )
    renderRow(endpoint())

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))

    expect(await screen.findByText('API key rejected')).toBeInTheDocument()
    expect(screen.queryByText('API Key Set')).not.toBeInTheDocument()
  })

  it('does not mark a key as rejected for other discovery failures', async () => {
    vi.mocked(discoverEndpointModels).mockRejectedValue(
      Object.assign(new Error('Upstream endpoint returned HTTP 500.'), { status: 502 }),
    )
    renderRow(endpoint())

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Upstream endpoint returned HTTP 500.')
    expect(screen.getByText('API Key Set')).toBeInTheDocument()
    expect(screen.queryByText('API key rejected')).not.toBeInTheDocument()
  })

  it('clears the rejected status after a later successful model discovery', async () => {
    vi.mocked(discoverEndpointModels)
      .mockRejectedValueOnce(Object.assign(new Error('Upstream endpoint returned HTTP 401.'), { status: 502 }))
      .mockResolvedValueOnce({ models: [] })
    renderRow(endpoint())

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))
    expect(await screen.findByText('API key rejected')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))

    expect(await screen.findByText('No models returned.')).toBeInTheDocument()
    expect(screen.queryByText('API key rejected')).not.toBeInTheDocument()
    expect(screen.getByText('API Key Set')).toBeInTheDocument()
  })

  it('clears the rejected status when the endpoint is saved', async () => {
    vi.mocked(discoverEndpointModels).mockRejectedValue(
      Object.assign(new Error('Upstream endpoint returned HTTP 401.'), { status: 502 }),
    )
    vi.mocked(updateEndpoint).mockResolvedValue(endpoint())
    renderRow(endpoint())

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))
    expect(await screen.findByText('API key rejected')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit gw' }))
    fireEvent.change(screen.getByPlaceholderText('Leave blank to keep existing API key'), {
      target: { value: 'replacement-key' },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Save Endpoint' }))

    await waitFor(() => expect(updateEndpoint).toHaveBeenCalled())
    await waitFor(() => expect(screen.queryByText('API key rejected')).not.toBeInTheDocument())
  })

  // #954 shipped the same class of bug for plugins: the verdict lived only in React state, so a reload made a row the
  // browser had already seen fail read as the greenest possible signal.
  it('keeps a rejected key flagged across a reload', () => {
    localStorage.setItem('endpoint-key-rejected-e-1', String(Date.now()))

    renderRow(endpoint())

    expect(screen.getByText('API key rejected')).toBeInTheDocument()
    expect(screen.queryByText('API Key Set')).not.toBeInTheDocument()
  })

  // #959 AC: the badge above reads the same whether this visit saw the rejection or the browser only remembers it,
  // so the UI has to say which. #961 review: it must be readable without a pointer, so as text, not only a `title`.
  it('says where the rejection came from when it was only remembered', () => {
    localStorage.clear()
    localStorage.setItem('endpoint-key-rejected-e-remembered', String(Date.now()))

    renderRow(endpoint({ id: 'e-remembered' }))

    expect(screen.getByText(/Remembered from an earlier visit to this address/)).toBeInTheDocument()
    expect(screen.getByText('API key rejected').getAttribute('title')).toMatch(
      /Remembered from an earlier visit to this address/,
    )
  })

  // The other half of #959: a rejection observed now must not be hedged as if it were stale hearsay.
  it('does not call a rejection remembered when this visit observed it', async () => {
    localStorage.clear()
    vi.mocked(discoverEndpointModels).mockRejectedValue(
      Object.assign(new Error('Upstream endpoint returned HTTP 401.'), { status: 502 }),
    )
    renderRow(endpoint({ id: 'e-in-session' }))

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))
    expect(await screen.findByText('API key rejected')).toBeInTheDocument()

    expect(screen.getByText('API key rejected').getAttribute('title')).not.toMatch(/Remembered from an earlier visit/)
    expect(screen.queryByText(/Remembered from an earlier visit/)).not.toBeInTheDocument()
  })

  it('stores only the time of the rejection, never key material', async () => {
    vi.mocked(discoverEndpointModels).mockRejectedValue(
      Object.assign(new Error('Upstream endpoint returned HTTP 401.'), { status: 502 }),
    )
    renderRow(endpoint())

    fireEvent.click(screen.getByRole('button', { name: 'Discover Models' }))
    expect(await screen.findByText('API key rejected')).toBeInTheDocument()

    // A timestamp, so the badge can say how stale the evidence is; nothing else may end up in plain-text storage.
    expect(localStorage.getItem('endpoint-key-rejected-e-1')).toMatch(/^\d+$/)
  })

  it('reports an unreadable key rather than a rejected one when both are stored', () => {
    localStorage.setItem('endpoint-key-rejected-e-1', String(Date.now()))

    renderRow(endpoint({ secretUnreadable: true }))

    expect(screen.getByText(/re-enter api key/i)).toBeInTheDocument()
    expect(screen.queryByText('API key rejected')).not.toBeInTheDocument()
  })

  it('forgets the stored rejection when the endpoint is deleted', async () => {
    vi.mocked(deleteEndpoint).mockResolvedValue(undefined)
    localStorage.setItem('endpoint-key-rejected-e-1', String(Date.now()))

    const view = render(
      <ConfirmProvider>
        <EndpointsSettingsTab endpoints={[endpoint()]} onEndpointsChange={vi.fn()} />
      </ConfirmProvider>,
    )
    expect(view.getByText('API key rejected')).toBeInTheDocument()

    fireEvent.click(view.getByRole('button', { name: 'Delete gw' }))
    const dialog = await view.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete endpoint' }))
    await vi.waitFor(() => expect(deleteEndpoint).toHaveBeenCalledWith('e-1'))

    expect(localStorage.getItem('endpoint-key-rejected-e-1')).toBeNull()
  })
})

describe('endpoint delete confirmation', () => {
  it('names the bots that lose their endpoint and clears them locally after the delete', async () => {
    const onBotsChange = vi.fn()
    const bot = { id: 'b1', name: 'Developer', llmEndpointId: 'e-1' } as BotResponse
    const other = { id: 'b2', name: 'Tester', llmEndpointId: 'e-2' } as BotResponse
    render(
      <ConfirmProvider>
        <EndpointsSettingsTab endpoints={[endpoint()]} onEndpointsChange={vi.fn()} bots={[bot, other]} onBotsChange={onBotsChange} />
      </ConfirmProvider>,
    )

    fireEvent.click(screen.getByRole('button', { name: /delete/i }))

    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Developer')
    expect(dialog).not.toHaveTextContent('Tester')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete endpoint' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    await waitFor(() => expect(onBotsChange).toHaveBeenCalledWith([{ ...bot, llmEndpointId: null }, other]))
  })
})

// Issue 717: the action resolves at answer time, so the write-back must use the current
// lists. A refresh while the dialog was open must not be undone by the delete.
describe('endpoint delete against a list refreshed while the dialog is open (issue 717)', () => {
  it('writes back the refreshed endpoint list instead of the one from the opening render', async () => {
    vi.mocked(deleteEndpoint).mockResolvedValue(undefined)
    const onEndpointsChange = vi.fn()
    const opened = [endpoint({ id: 'e-1', name: 'gw' }), endpoint({ id: 'e-2', name: 'local' })]
    const { rerender } = render(
      <ConfirmProvider>
        <EndpointsSettingsTab endpoints={opened} onEndpointsChange={onEndpointsChange} />
      </ConfirmProvider>,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Delete gw' }))
    const dialog = await screen.findByRole('alertdialog')

    // Another window deleted `local` and created `vllm` while this dialog was open.
    rerender(
      <ConfirmProvider>
        <EndpointsSettingsTab
          endpoints={[endpoint({ id: 'e-1', name: 'gw' }), endpoint({ id: 'e-3', name: 'vllm' })]}
          onEndpointsChange={onEndpointsChange}
        />
      </ConfirmProvider>,
    )

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete endpoint' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(deleteEndpoint).toHaveBeenCalledWith('e-1')
    expect(onEndpointsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'e-3' })])
  })
})

// Issue 731: the dialog names the bots that lose their endpoint, and the action clears
// exactly the ones still bound when the user answers. A bot deleted in the meantime is
// reported instead of silently dropping out of the list the dialog promised.
describe('endpoint delete versus bots removed while the dialog is open (issue 731)', () => {
  const boundBot = (id: string, name: string): BotResponse =>
    ({ id, name, llmEndpointId: 'e-1' }) as BotResponse

  const tab = (bots: BotResponse[], onBotsChange: (bots: BotResponse[]) => void) => (
    <ConfirmProvider>
      <EndpointsSettingsTab
        endpoints={[endpoint()]}
        onEndpointsChange={vi.fn()}
        bots={bots}
        onBotsChange={onBotsChange}
      />
    </ConfirmProvider>
  )

  it('names both bound bots and unbinds both when neither disappeared', async () => {
    vi.mocked(deleteEndpoint).mockResolvedValue(undefined)
    const onBotsChange = vi.fn()
    render(tab([boundBot('b-1', 'Developer'), boundBot('b-2', 'Tester')], onBotsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete gw' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Developer')
    expect(dialog).toHaveTextContent('Tester')

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete endpoint' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(onBotsChange).toHaveBeenCalledWith([
      { ...boundBot('b-1', 'Developer'), llmEndpointId: null },
      { ...boundBot('b-2', 'Tester'), llmEndpointId: null },
    ])
    expect(screen.queryByText(/already deleted elsewhere/)).not.toBeInTheDocument()
  })

  it('reports the bot that was deleted elsewhere while the dialog was open', async () => {
    vi.mocked(deleteEndpoint).mockResolvedValue(undefined)
    const onBotsChange = vi.fn()
    const { rerender } = render(tab([boundBot('b-1', 'Developer'), boundBot('b-2', 'Tester')], onBotsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete gw' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Developer')
    expect(dialog).toHaveTextContent('Tester')

    // Another window deleted Tester after this dialog was built.
    rerender(tab([boundBot('b-1', 'Developer')], onBotsChange))

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete endpoint' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(onBotsChange).toHaveBeenCalledWith([{ ...boundBot('b-1', 'Developer'), llmEndpointId: null }])
    expect(screen.getByText(/1 of the 2 bots named had already been deleted elsewhere/)).toBeInTheDocument()
  })
})

describe('endpoint token budget', () => {
  function openNewForm() {
    render(<EndpointsSettingsTab endpoints={[]} onEndpointsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new endpoint/i }))
    fireEvent.change(screen.getByLabelText(/endpoint name/i), { target: { value: 'vllm-internal' } })
    fireEvent.change(screen.getByLabelText(/base url/i), { target: { value: 'http://localhost:8000/v1' } })
  }

  it('explains the field and inherits by default (sends -1)', async () => {
    vi.mocked(createEndpoint).mockResolvedValue(endpoint())
    openNewForm()

    expect(screen.getByLabelText(/max tokens per run/i)).toHaveAccessibleDescription(/0 = unlimited, empty = use the default/i)
    fireEvent.click(screen.getByRole('button', { name: /create endpoint/i }))

    await waitFor(() => expect(createEndpoint).toHaveBeenCalledWith(expect.objectContaining({ maxTokensPerRun: -1 })))
  })

  it('sends 0 for unlimited and a number for a cap', async () => {
    vi.mocked(createEndpoint).mockResolvedValue(endpoint())
    openNewForm()

    fireEvent.change(screen.getByLabelText(/max tokens per run/i), { target: { value: '0' } })
    fireEvent.click(screen.getByRole('button', { name: /create endpoint/i }))

    await waitFor(() => expect(createEndpoint).toHaveBeenCalledWith(expect.objectContaining({ maxTokensPerRun: 0 })))
  })

  it('shows the stored budget when editing and in the row', () => {
    render(<EndpointsSettingsTab endpoints={[endpoint({ maxTokensPerRun: 500000 })]} onEndpointsChange={vi.fn()} />)

    expect(screen.getByText(/500000 tokens per run|500,000 tokens per run/)).toBeInTheDocument()
  })
})

describe('endpoint validation errors (issue 408)', () => {
  it('marks Base URL invalid, describes it with the server message and moves focus to it', async () => {
    vi.mocked(createEndpoint).mockRejectedValue(new Error('BaseUrl must be a valid HTTP or HTTPS URL.'))
    render(<EndpointsSettingsTab endpoints={[]} onEndpointsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new endpoint/i }))
    fireEvent.change(screen.getByLabelText(/endpoint name/i), { target: { value: 'ftp-ep' } })
    fireEvent.change(screen.getByLabelText(/base url/i), { target: { value: 'ftp://nope' } })
    fireEvent.click(screen.getByRole('button', { name: /create endpoint/i }))

    const baseUrl = screen.getByLabelText(/base url/i)
    await waitFor(() => expect(baseUrl).toHaveAttribute('aria-invalid', 'true'))
    expect(baseUrl).toHaveAccessibleDescription(/valid HTTP or HTTPS URL/)
    await waitFor(() => expect(baseUrl).toHaveFocus())
  })
})

describe('endpoint save button while saving', () => {
  it('stays focusable (aria-disabled) and ignores a second activation', async () => {
    vi.mocked(createEndpoint).mockReturnValue(new Promise(() => {}))
    render(<EndpointsSettingsTab endpoints={[]} onEndpointsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new endpoint/i }))
    fireEvent.change(screen.getByLabelText(/endpoint name/i), { target: { value: 'slow' } })
    fireEvent.change(screen.getByLabelText(/base url/i), { target: { value: 'http://localhost:8000/v1' } })

    const submit = screen.getByRole('button', { name: /create endpoint/i })
    submit.focus()
    fireEvent.click(submit)

    const saving = await screen.findByRole('button', { name: /saving/i })
    expect(saving).not.toBeDisabled()
    expect(saving).toHaveAttribute('aria-disabled', 'true')
    expect(saving).toHaveFocus()
    fireEvent.click(saving)
    expect(createEndpoint).toHaveBeenCalledTimes(1)
  })
})
