import { useEffect, useRef, useState } from 'react'
import { fetchApprovals } from '../api/client'
import type { PendingApprovalResponse } from '../types/api'

const signature = (list: PendingApprovalResponse[]) => list.map((a) => `${a.id}:${a.status}`).join('|')

/**
 * Pending approvals of every room, refreshed on an interval so a request raised in a room
 * the user is not looking at is still visible. Keeps the last list on network errors.
 */
export function usePendingApprovals(intervalMs = 5000): PendingApprovalResponse[] {
  const [approvals, setApprovals] = useState<PendingApprovalResponse[]>([])
  const currentRef = useRef(approvals)

  useEffect(() => {
    let disposed = false
    const load = () => {
      fetchApprovals('Pending')
        .then((latest) => {
          if (disposed || signature(currentRef.current) === signature(latest)) return
          currentRef.current = latest
          setApprovals(latest)
        })
        .catch(() => {})
    }

    load()
    const timer = setInterval(load, intervalMs)
    return () => {
      disposed = true
      clearInterval(timer)
    }
  }, [intervalMs])

  return approvals
}
