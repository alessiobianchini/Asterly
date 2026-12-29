import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useTurboAuditLog } from './useTurboAuditLog'
import { fetchAuditEntries } from '../api/client'
import type { AuditEntryResponse } from '../types/api'

vi.mock('../api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/client')>()),
  fetchAuditEntries: vi.fn(),
}))

function deferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

function auditEntry(action: string): AuditEntryResponse {
  return {
    id: `entry-${action}`,
    createdAt: '2026-11-30T10:00:00Z',
    action,
    chatRoomId: 'room-1',
    runId: null,
    botName: 'Tester',
    target: 'room-1',
    outcome: 'Success',
    detail: '',
    actor: 'owner',
    osUser: null,
    clientIp: null,
  }
}

describe('useTurboAuditLog request ordering', () => {
  beforeEach(() => {
    vi.mocked(fetchAuditEntries).mockReset()
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('keeps the newest entries when a single load resolves', async () => {
    vi.mocked(fetchAuditEntries).mockResolvedValue([
      auditEntry('turbo.granted'),
      auditEntry('room.message.sent'),
    ])
    const { result } = renderHook(() => useTurboAuditLog())

    await act(async () => {
      await result.current.loadTurboAudit('room-1')
    })

    expect(result.current.turboAuditEntries.map((entry) => entry.action)).toEqual(['turbo.granted'])
    expect(result.current.turboAuditError).toBeNull()
  })

  it('keeps the second result when the first load resolves last', async () => {
    const first = deferred<AuditEntryResponse[]>()
    const second = deferred<AuditEntryResponse[]>()
    vi.mocked(fetchAuditEntries)
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise)
    const { result } = renderHook(() => useTurboAuditLog())

    await act(async () => {
      const firstLoad = result.current.loadTurboAudit('room-1')
      const secondLoad = result.current.loadTurboAudit('room-1')
      // The second request answers first; the stale one lands after it.
      second.resolve([auditEntry('turbo.second')])
      first.resolve([auditEntry('turbo.first')])
      await Promise.allSettled([firstLoad, secondLoad])
    })

    expect(result.current.turboAuditEntries.map((entry) => entry.action)).toEqual(['turbo.second'])
    expect(fetchAuditEntries).toHaveBeenCalledTimes(2)
  })

  it('keeps the second error when the first load succeeds last', async () => {
    const first = deferred<AuditEntryResponse[]>()
    const second = deferred<AuditEntryResponse[]>()
    vi.mocked(fetchAuditEntries)
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise)
    const { result } = renderHook(() => useTurboAuditLog())

    await act(async () => {
      const firstLoad = result.current.loadTurboAudit('room-1')
      const secondLoad = result.current.loadTurboAudit('room-1')
      second.reject(new Error('Audit endpoint unavailable'))
      first.resolve([auditEntry('turbo.stale')])
      await Promise.allSettled([firstLoad, secondLoad])
    })

    expect(result.current.turboAuditError).toBe('Audit endpoint unavailable')
    expect(result.current.turboAuditEntries).toEqual([])
  })

  it('keeps the second error when the first load rejects last', async () => {
    const first = deferred<AuditEntryResponse[]>()
    const second = deferred<AuditEntryResponse[]>()
    vi.mocked(fetchAuditEntries)
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise)
    const { result } = renderHook(() => useTurboAuditLog())

    await act(async () => {
      const firstLoad = result.current.loadTurboAudit('room-1')
      const secondLoad = result.current.loadTurboAudit('room-1')
      second.reject(new Error('Newer failure'))
      first.reject(new Error('Stale failure'))
      await Promise.allSettled([firstLoad, secondLoad])
    })

    expect(result.current.turboAuditError).toBe('Newer failure')
  })

  it('clears a stale error when a newer load succeeds', async () => {
    const first = deferred<AuditEntryResponse[]>()
    vi.mocked(fetchAuditEntries)
      .mockReturnValueOnce(first.promise)
      .mockResolvedValueOnce([auditEntry('turbo.current')])
    const { result } = renderHook(() => useTurboAuditLog())

    await act(async () => {
      const firstLoad = result.current.loadTurboAudit('room-1')
      const secondLoad = result.current.loadTurboAudit('room-1')
      first.resolve([auditEntry('turbo.stale')])
      await Promise.allSettled([firstLoad, secondLoad])
    })

    expect(result.current.turboAuditError).toBeNull()
    expect(result.current.turboAuditEntries.map((entry) => entry.action)).toEqual(['turbo.current'])
  })
})
