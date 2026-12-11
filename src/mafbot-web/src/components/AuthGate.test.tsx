import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { AuthGate } from './AuthGate'
import { AUTH_REQUIRED_EVENT } from '../api/client'

type Reply = { status: number; redirected?: boolean; body?: unknown }

function mockFetch(login: Reply, keysFolder: string | null = 'C:\\Users\\me\\AppData\\Local\\MAFBot\\keys') {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, _init?: RequestInit) => {
    const url = String(input)
    if (url.endsWith('/auth/info')) {
      return new Response(JSON.stringify({ keysFolder }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    return { ok: login.status < 400, status: login.status, redirected: login.redirected ?? false } as Response
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

function submitToken(value: string) {
  const field = screen.getByLabelText(/access token/i)
  fireEvent.change(field, { target: { value } })
  fireEvent.submit(field.closest('form')!)
}

function openGate() {
  render(
    <AuthGate>
      <p>workspace</p>
    </AuthGate>,
  )
  act(() => {
    window.dispatchEvent(new Event(AUTH_REQUIRED_EVENT))
  })
}

describe('AuthGate', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('replaces the app with a sign-in screen when the API asks for authentication', async () => {
    mockFetch({ status: 401 })
    render(
      <AuthGate>
        <p>workspace</p>
      </AuthGate>,
    )
    expect(screen.getByText('workspace')).toBeInTheDocument()

    act(() => {
      window.dispatchEvent(new Event(AUTH_REQUIRED_EVENT))
    })

    expect(screen.queryByText('workspace')).not.toBeInTheDocument()
    expect(screen.getByRole('heading', { name: /sign-in required/i })).toBeInTheDocument()
    expect(screen.getByLabelText(/access token/i)).toBeInTheDocument()
    expect(await screen.findByText(/C:\\Users\\me\\AppData\\Local\\MAFBot\\keys/)).toBeInTheDocument()
  })

  it('shows an inline error tied to the field and keeps the focus there when the token is rejected', async () => {
    const fetchMock = mockFetch({ status: 401 })
    openGate()

    submitToken('wrong')

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(/not valid/i)
    const field = screen.getByLabelText(/access token/i)
    expect(field).toHaveAttribute('aria-describedby', expect.stringContaining(alert.id))
    expect(field).toHaveAttribute('aria-invalid', 'true')
    expect(field).toHaveFocus()
    const post = fetchMock.mock.calls.find(([url]) => String(url).endsWith('/auth/login'))
    expect(post?.[1]?.method).toBe('POST')
    expect(String(post?.[0])).not.toContain('wrong')
  })

  it('tells a rate limit apart from a wrong token', async () => {
    mockFetch({ status: 429 })
    openGate()

    submitToken('anything')

    expect(await screen.findByRole('alert')).toHaveTextContent(/too many attempts/i)
  })

  it('toggles the visibility of the token', () => {
    mockFetch({ status: 401 })
    openGate()
    const field = screen.getByLabelText(/access token/i)
    expect(field).toHaveAttribute('type', 'password')

    fireEvent.click(screen.getByRole('button', { name: /show token/i }))
    expect(field).toHaveAttribute('type', 'text')

    fireEvent.click(screen.getByRole('button', { name: /hide token/i }))
    expect(field).toHaveAttribute('type', 'password')
  })

  it('reloads the app once the token is accepted', async () => {
    mockFetch({ status: 200, redirected: true })
    const reload = vi.fn()
    vi.stubGlobal('location', { ...window.location, reload })
    openGate()

    submitToken('good')

    await waitFor(() => expect(reload).toHaveBeenCalled())
  })
})
