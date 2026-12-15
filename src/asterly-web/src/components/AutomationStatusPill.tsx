import { Fragment, useEffect, useState } from 'react'
import { fetchAppSettings, getRoomAutomation } from '../api/client'
import type { RoomAutomationState } from '../types/api'

/**
 * Room-header status for why a room is quiet (issue 576). Two facts decide it: the app-wide master
 * switch (`Automation:Enabled`), which stops both jobs for every room, and this room's own heartbeat
 * and watchdog intervals. The master switch has no runtime writer, so it is read once per mount; the
 * room state is re-read whenever the selected room changes, because that is the same endpoint the
 * settings form saves through, so the header cannot contradict the form.
 */
export function AutomationStatusPill({ roomId }: { roomId?: string | null } = {}) {
  const [automationEnabled, setAutomationEnabled] = useState<boolean | null>(null)
  // Keyed by the room it was read for, so a slow reply for a room that is no longer open cannot
  // describe the one on screen.
  const [roomState, setRoomState] = useState<{ roomId: string; state: RoomAutomationState } | null>(null)
  const [failedRoomId, setFailedRoomId] = useState<string | null>(null)
  const [appError, setAppError] = useState<string | null>(null)
  const [reloadKey, setReloadKey] = useState(0)

  useEffect(() => {
    let cancelled = false
    fetchAppSettings()
      .then((settings) => {
        if (cancelled) return
        setAutomationEnabled(settings.automationEnabled)
        setAppError(null)
      })
      .catch(() => {
        // Never fall back to "on": a silent failure would hide the pill and imply the room runs.
        if (!cancelled) setAppError('Could not check whether automation is paused.')
      })
    return () => {
      cancelled = true
    }
  }, [reloadKey])

  useEffect(() => {
    if (!roomId) return
    let cancelled = false
    getRoomAutomation(roomId)
      .then((state) => {
        if (cancelled) return
        setRoomState({ roomId, state })
        setFailedRoomId(null)
      })
      .catch(() => {
        // A room whose state failed to load must not read as "no automation configured".
        if (!cancelled) setFailedRoomId(roomId)
      })
    return () => {
      cancelled = true
    }
  }, [roomId, reloadKey])

  const error = appError ?? (roomId && failedRoomId === roomId ? "Could not check this room's automation." : null)
  if (error) {
    return (
      <span
        role="alert"
        className="flex items-center gap-2 rounded-full bg-amber-50 px-2.5 py-0.5 text-xs font-medium text-amber-900"
      >
        {error}
        <button
          type="button"
          onClick={() => setReloadKey((key) => key + 1)}
          className="rounded border border-amber-400 px-1.5 py-0.5 font-semibold hover:bg-amber-100"
        >
          Try again
        </button>
      </span>
    )
  }

  // Paused everywhere is the whole explanation, so it wins over the per-room detail.
  if (automationEnabled === false) {
    return (
      <span
        role="status"
        aria-label="Automation: Paused app-wide"
        className="rounded-full bg-amber-50 px-2.5 py-0.5 text-xs font-medium text-amber-900"
      >
        Paused app-wide
      </span>
    )
  }

  // Say nothing until the master switch resolves: a room reply that lands first would announce
  // "automation is running" and then flip to "Paused app-wide" — the same never-claim-while-unknown
  // rule the room branch below applies to its own read.
  if (automationEnabled === null) return null

  const room = roomId && roomState?.roomId === roomId ? roomState.state : null
  if (!room) return null

  const jobs = [
    ...(room.heartbeatEnabled ? [`Heartbeat every ${room.heartbeatMinutes} min`] : []),
    ...(room.watchdogEnabled ? [`Watchdog after ${room.stallMinutes} min idle`] : []),
  ]

  // Nothing configured for this room: read from the server rather than from a half-filled form, so
  // the claim that it will not wake up on its own is one we can actually make. The label repeats the
  // visible text verbatim: role="status" computes no name from content, and a shorter label would
  // fail WCAG 2.5.3 because voice control would not match what the operator sees.
  if (jobs.length === 0) {
    return (
      <span
        role="status"
        aria-label="No automation: this room will not resume on its own"
        className="rounded-full bg-slate-50 px-2.5 py-0.5 text-xs font-medium text-slate-600"
      >
        No automation: this room will not resume on its own
      </span>
    )
  }

  return (
    <span
      role="status"
      aria-label={`Room automation: ${jobs.join(', ')}`}
      className="rounded-full bg-indigo-50 px-2.5 py-0.5 text-xs font-medium text-indigo-700"
    >
      {jobs.map((job, index) => (
        <Fragment key={job}>
          {index > 0 && (
            // Decorative separator: announced through the label above, not as a character.
            <span aria-hidden="true">{' · '}</span>
          )}
          {job}
        </Fragment>
      ))}
    </span>
  )
}
