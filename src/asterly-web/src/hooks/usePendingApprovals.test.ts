import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, renderHook } from '@testing-library/react'
import { usePendingApprovals } from './usePendingApprovals'
import { fetchApprovals } from '../api/client'
import type { PendingApprovalResponse } from '../types/api'

vi.mock('../api/client', () => ({
  fetchApprovals: vi.fn(),
}))

function makeApproval(id: string): PendingApprovalResponse {
  return {
    id,
    chatRoomId: 'room-1',
    botDefinitionId: 'bot-1',
    botName: 'Deployer',
    title: `Approve ${id}`,
    rationale: 'r',
    impact: 'i',
    status: 'Pending',
    comment: null,
    createdAt: '2026-11-30T10:00:00Z',
    resolvedAt: null,
  }
}

afterEach(() => {
  vi.useRealTimers()
  vi.clearAllMocks()
})

describe('usePendingApprovals', () => {
  it('loads pending approvals of all rooms and refreshes them on an interval', async () => {
    vi.useFakeTimers()
    vi.mocked(fetchApprovals).mockResolvedValue([makeApproval('a1')])

    const { result } = renderHook(() => usePendingApprovals(5000))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(0)
    })
    expect(fetchApprovals).toHaveBeenCalledWith('Pending')
    expect(result.current.map((a) => a.id)).toEqual(['a1'])
    const first = result.current

    // Unchanged list keeps the same reference.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000)
    })
    expect(result.current).toBe(first)

    vi.mocked(fetchApprovals).mockResolvedValue([makeApproval('a1'), makeApproval('a2')])
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000)
    })
    expect(result.current.map((a) => a.id)).toEqual(['a1', 'a2'])
  })

  it('keeps the last list on fetch errors and stops polling after unmount', async () => {
    vi.useFakeTimers()
    vi.mocked(fetchApprovals).mockResolvedValueOnce([makeApproval('a1')]).mockRejectedValue(new Error('offline'))

    const { result, unmount } = renderHook(() => usePendingApprovals(5000))
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000)
    })
    expect(result.current.map((a) => a.id)).toEqual(['a1'])

    unmount()
    vi.mocked(fetchApprovals).mockClear()
    await act(async () => {
      await vi.advanceTimersByTimeAsync(20000)
    })
    expect(fetchApprovals).not.toHaveBeenCalled()
  })
})
