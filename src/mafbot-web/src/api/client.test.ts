import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError, AUTH_REQUIRED_EVENT, BackendUnreachableError, fetchRooms, openRoomChatStream } from './client'

function jsonResponse(status: number, body: unknown, headers: Record<string, string> = {}) {
  // A fresh Response per call: a body can only be read once.
  return () => Promise.resolve(new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } }))
}

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('api client access errors', () => {
  it('signals that sign-in is required on 401', async () => {
    vi.stubGlobal('fetch', vi.fn(jsonResponse(401, { error: 'Authentication required.' })))
    const listener = vi.fn()
    window.addEventListener(AUTH_REQUIRED_EVENT, listener)

    await expect(fetchRooms()).rejects.toThrow('Authentication required.')
    expect(listener).toHaveBeenCalledTimes(1)

    await expect(openRoomChatStream('room-1', 'hi', new AbortController().signal)).rejects.toThrow('Authentication required.')
    expect(listener).toHaveBeenCalledTimes(2)
    window.removeEventListener(AUTH_REQUIRED_EVENT, listener)
  })

  it('surfaces the retry delay on 429', async () => {
    vi.stubGlobal('fetch', vi.fn(jsonResponse(429, { error: 'Too many requests. Retry in 30 s.' }, { 'Retry-After': '30' })))

    await expect(fetchRooms()).rejects.toThrow('Too many requests. Retry in 30 s.')
    await expect(openRoomChatStream('room-1', 'hi', new AbortController().signal)).rejects.toThrow('Too many requests. Retry in 30 s.')
  })

  it('falls back to Retry-After when a 429 has no JSON body', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(new Response('busy', { status: 429, headers: { 'Retry-After': '12' } }))))

    await expect(fetchRooms()).rejects.toThrow('Too many requests. Retry in 12 s.')
  })

  it('sends the access cookie with every request', async () => {
    const fetchMock = vi.fn(jsonResponse(200, []))
    vi.stubGlobal('fetch', fetchMock)

    await fetchRooms()
    expect(fetchMock).toHaveBeenCalledWith('/api/rooms', expect.objectContaining({ credentials: 'include' }))
  })

  it('explains that the backend is unreachable instead of a raw network error', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.reject(new TypeError('Failed to fetch'))))

    await expect(fetchRooms()).rejects.toThrow('Cannot reach the MAFBot backend')
    await expect(openRoomChatStream('room-1', 'hi', new AbortController().signal)).rejects.toBeInstanceOf(BackendUnreachableError)
  })

  it('keeps aborts as aborts', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.reject(new DOMException('The operation was aborted.', 'AbortError'))))

    await expect(openRoomChatStream('room-1', 'hi', new AbortController().signal)).rejects.toMatchObject({ name: 'AbortError' })
  })

  it('reports a busy room (409) with its status code and message', async () => {
    vi.stubGlobal('fetch', vi.fn(jsonResponse(409, { error: 'Room is busy: a run is already in progress.' })))

    const error = await openRoomChatStream('room-1', 'hi', new AbortController().signal).catch((e: unknown) => e)
    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).status).toBe(409)
    expect((error as ApiError).message).toContain('Room is busy')
  })

  it('asks the server to replace the active run only when requested', async () => {
    const fetchMock = vi.fn((_url: string, _init?: RequestInit) => Promise.resolve(new Response('', { status: 200 })))
    vi.stubGlobal('fetch', fetchMock)

    await openRoomChatStream('room-1', 'hi', new AbortController().signal)
    await openRoomChatStream('room-1', 'hi', new AbortController().signal, true)

    const bodies = fetchMock.mock.calls.map(([, init]) => JSON.parse(String(init?.body)))
    expect(bodies).toEqual([
      { message: 'hi', replaceActiveRun: false },
      { message: 'hi', replaceActiveRun: true },
    ])
  })
})
