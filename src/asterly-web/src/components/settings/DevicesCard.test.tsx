import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { DevicesCard } from './DevicesCard'

const TOKEN = 'asterly_dt_ExampleTokenValue0123456789abcdefghijk'

interface Row {
  id: string
  label: string
  createdAt: string
  lastUsedAt: string | null
  expiresAt: string | null
  revokedAt: string | null
  status: 'active' | 'expired' | 'revoked'
}

function row(over: Partial<Row> = {}): Row {
  return {
    id: 'a1',
    label: 'Office laptop',
    createdAt: '2026-12-01T10:00:00Z',
    lastUsedAt: null,
    expiresAt: null,
    revokedAt: null,
    status: 'active',
    ...over,
  }
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function setup(kind: 'owner' | 'device', rows: Row[] = []) {
  const state = { rows: [...rows] }
  const mock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    if (url.endsWith('/api/system/credential')) return json({ kind, label: kind === 'device' ? 'Phone' : null })
    if (url.endsWith('/api/system/access-tokens') && init?.method === 'POST') {
      const body = JSON.parse(String(init.body)) as { label: string; expiresAt: string | null }
      const created = row({ id: 'n1', label: body.label, expiresAt: body.expiresAt })
      state.rows.push(created)
      return json({ info: created, token: TOKEN, auditRecorded: true }, 201)
    }
    if (url.endsWith('/api/system/access-tokens')) return json({ tokens: state.rows })
    if (init?.method === 'DELETE') {
      state.rows = state.rows.map((r) => (url.endsWith(r.id) ? { ...r, status: 'revoked' as const, revokedAt: '2026-12-02T10:00:00Z' } : r))
      return new Response(null, { status: 204 })
    }
    return json({})
  })
  return { mock, state }
}

afterEach(() => vi.restoreAllMocks())

describe('DevicesCard', () => {
  it('lists devices with status, created, last used and expiry, and an empty state', async () => {
    setup('owner', [row({ lastUsedAt: '2026-12-02T09:00:00Z', expiresAt: '2027-01-01T00:00:00Z' })])
    render(<DevicesCard />)
    const list = await screen.findByRole('list', { name: 'Device tokens' })
    expect(within(list).getByText('Office laptop')).toBeInTheDocument()
    expect(within(list).getByText('active')).toBeInTheDocument()
    expect(within(list).getByText('Created')).toBeInTheDocument()
    expect(within(list).getByText('Last used')).toBeInTheDocument()
    expect(within(list).getByText('Expires')).toBeInTheDocument()
  })

  it('shows an empty state when there are no tokens', async () => {
    setup('owner')
    render(<DevicesCard />)
    expect(await screen.findByText(/No device tokens yet/)).toBeInTheDocument()
  })

  it('creates a token, shows it once with a copy button and a warning, then forgets it', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    const { mock } = setup('owner')
    render(<DevicesCard />)
    fireEvent.change(await screen.findByLabelText('Device label'), { target: { value: 'Phone' } })
    fireEvent.change(screen.getByLabelText('Expires'), { target: { value: '30' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create token' }))

    const region = await screen.findByRole('region', { name: 'New device token' })
    expect(within(region).getByText(/shown only once/)).toBeInTheDocument()
    expect(within(region).getByLabelText('Device token')).toHaveValue(TOKEN)
    const post = mock.mock.calls.find(([, init]) => init?.method === 'POST')
    const sent = JSON.parse(String(post?.[1]?.body)) as { label: string; expiresAt: string | null }
    expect(sent.label).toBe('Phone')
    expect(sent.expiresAt).not.toBeNull()

    fireEvent.click(within(region).getByRole('button', { name: /copy token/i }))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(TOKEN))

    fireEvent.click(within(region).getByRole('button', { name: 'I copied it' }))
    expect(screen.queryByDisplayValue(TOKEN)).not.toBeInTheDocument()
  })

  it('shows the server message when a label is refused', async () => {
    const mock = setup('owner').mock
    mock.mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.endsWith('/api/system/credential')) return json({ kind: 'owner', label: null })
      if (init?.method === 'POST') return json({ error: 'A device token with this label is already active.' }, 409)
      return json({ tokens: [] })
    })
    render(<DevicesCard />)
    fireEvent.change(await screen.findByLabelText('Device label'), { target: { value: 'Phone' } })
    fireEvent.click(screen.getByRole('button', { name: 'Create token' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('already active')
  })

  it('revokes only after the confirm dialog is accepted', async () => {
    const { mock } = setup('owner', [row()])
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    render(<DevicesCard />)
    fireEvent.click(await screen.findByRole('button', { name: 'Revoke token Office laptop' }))
    await waitFor(() => expect(mock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(true))
    await waitFor(() => expect(screen.getByText('revoked')).toBeInTheDocument())
    expect(screen.queryByRole('button', { name: /Revoke token/ })).not.toBeInTheDocument()
  })

  it('does not revoke when the confirm dialog is declined', async () => {
    const { mock } = setup('owner', [row()])
    vi.spyOn(window, 'confirm').mockReturnValue(false)
    render(<DevicesCard />)
    fireEvent.click(await screen.findByRole('button', { name: 'Revoke token Office laptop' }))
    await Promise.resolve()
    expect(mock.mock.calls.some(([, init]) => init?.method === 'DELETE')).toBe(false)
  })

  it('explains itself instead of showing a form when signed in with a device token', async () => {
    const { mock } = setup('device')
    render(<DevicesCard />)
    expect(await screen.findByRole('note')).toHaveTextContent('Phone')
    expect(screen.queryByLabelText('Device label')).not.toBeInTheDocument()
    expect(mock.mock.calls.some(([url]) => String(url).endsWith('/api/system/access-tokens'))).toBe(false)
  })

  it('offers a retry when the list cannot be read', async () => {
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) =>
      String(input).endsWith('/api/system/credential') ? json({ kind: 'owner', label: null }) : json({ error: 'The device tokens could not be read.' }, 503))
    render(<DevicesCard />)
    expect(await screen.findByRole('alert')).toHaveTextContent('could not be read')
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument()
  })
})
