import { useRef, useState } from 'react'
import { fetchAuditEntries } from '../api/client'
import type { AuditEntryResponse } from '../types/api'

/** Owns the Turbo Log panel state and its request-ordering guard for one room. */
export function useTurboAuditLog() {
  const [turboAuditEntries, setTurboAuditEntries] = useState<AuditEntryResponse[]>([])
  const [turboAuditError, setTurboAuditError] = useState<string | null>(null)
  const [turboAuditRoomId, setTurboAuditRoomId] = useState<string | null>(null)
  const [isTurboAuditOpen, setIsTurboAuditOpen] = useState(false)
  const turboAuditRequestId = useRef(0)

  async function loadTurboAudit(roomId: string) {
    const requestId = ++turboAuditRequestId.current
    setTurboAuditError(null)
    try {
      const entries = await fetchAuditEntries(roomId)
      if (requestId !== turboAuditRequestId.current) return
      setTurboAuditEntries(entries.filter((entry) =>
        entry.action.startsWith('turbo.'),
      ))
    } catch (err: unknown) {
      if (requestId !== turboAuditRequestId.current) return
      setTurboAuditError(err instanceof Error ? err.message : 'Failed to load Turbo Log.')
    }
  }

  async function handleToggleTurboAudit(roomId: string) {
    const isVisibleForActiveRoom = isTurboAuditOpen && turboAuditRoomId === roomId
    const shouldOpen = !isVisibleForActiveRoom
    setIsTurboAuditOpen(shouldOpen)
    if (shouldOpen) {
      setTurboAuditRoomId(roomId)
      await loadTurboAudit(roomId)
    }
  }

  return {
    turboAuditEntries,
    turboAuditError,
    turboAuditRoomId,
    isTurboAuditOpen,
    setIsTurboAuditOpen,
    loadTurboAudit,
    handleToggleTurboAudit,
  }
}
