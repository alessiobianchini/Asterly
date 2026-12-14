import { afterEach, describe, expect, it, vi } from 'vitest'
import { ApiError, AUTH_REQUIRED_EVENT, BackendUnreachableError, fetchRooms, getRoomAutomation, openRoomChatStream, updateRoomAutomation } from './client'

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

    await expect(fetchRooms()).rejects.toThrow('Cannot reach the Asterly backend')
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

describe('api client per-room automation concurrency (issue 577)', () => {
  const automationBody = { heartbeatEnabled: true, heartbeatMinutes: 15, watchdogEnabled: false, stallMinutes: 10 }

  it('hands back the ETag of the automation state it read', async () => {
    vi.stubGlobal('fetch', vi.fn(jsonResponse(200, automationBody, { ETag: '"v1"' })))

    const state = await getRoomAutomation('room-1')
    expect(state).toEqual({ ...automationBody, etag: '"v1"' })
  })

  it('sends the loaded ETag as If-Match and returns the saved state with its new one', async () => {
    const fetchMock = vi.fn((_url: string, _init?: RequestInit) =>
      Promise.resolve(new Response(JSON.stringify(automationBody), { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"v2"' } })),
    )
    vi.stubGlobal('fetch', fetchMock)

    const saved = await updateRoomAutomation('room-1', { heartbeatEnabled: true, heartbeatMinutes: 20 }, '"v1"')

    const [, init] = fetchMock.mock.calls[0]
    expect(init?.headers).toMatchObject({ 'If-Match': '"v1"' })
    expect(JSON.parse(String(init?.body))).not.toHaveProperty('etag')
    expect(saved.etag).toBe('"v2"')
  })

  it('omits If-Match when no tag was loaded, keeping the save unconditional', async () => {
    const fetchMock = vi.fn((_url: string, _init?: RequestInit) =>
      Promise.resolve(new Response(JSON.stringify(automationBody), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    )
    vi.stubGlobal('fetch', fetchMock)

    const saved = await updateRoomAutomation('room-1', { heartbeatEnabled: true, heartbeatMinutes: 20 })

    const [, init] = fetchMock.mock.calls[0]
    expect(init?.headers).not.toHaveProperty('If-Match')
    expect(saved.etag).toBe('')
  })

  it('reports a refused save (409) with its status code so the form can react', async () => {
    vi.stubGlobal('fetch', vi.fn(jsonResponse(409, { error: 'The automation changed since it was loaded. Reload it and apply the change again.' })))

    const error = await updateRoomAutomation('room-1', { heartbeatEnabled: true }, '"stale"').catch((e: unknown) => e)
    expect(error).toBeInstanceOf(ApiError)
    expect((error as ApiError).status).toBe(409)
  })
})
