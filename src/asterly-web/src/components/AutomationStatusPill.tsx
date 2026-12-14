import { useEffect, useState } from 'react'
import { fetchAppSettings } from '../api/client'

/**
 * Room-header status for the app-wide automation master switch (`Automation:Enabled`).
 * Heartbeat and watchdog run for no room while it is off, so a room whose own switches read
 * "on" must not look live (issue 576). The value has no runtime writer, so it is read on mount and
 * re-read only when the operator retries after a failed load.
 */
export function AutomationStatusPill() {
  const [automationEnabled, setAutomationEnabled] = useState<boolean | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [reloadKey, setReloadKey] = useState(0)

  useEffect(() => {
    let cancelled = false
    fetchAppSettings()
      .then((settings) => {
        if (cancelled) return
        setAutomationEnabled(settings.automationEnabled)
        setError(null)
      })
      .catch(() => {
        // Never fall back to "on": a silent failure would hide the pill and imply the room runs.
        if (!cancelled) setError('Could not check whether automation is paused.')
      })
    return () => {
      cancelled = true
    }
  }, [reloadKey])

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
          className="rounded border border-amber-400 px-1.5 py-0.5 font-semibold hover:bg-amber-100 focus-visible:outline-2 focus-visible:outline-amber-700"
        >
          Try again
        </button>
      </span>
    )
  }

  if (automationEnabled !== false) return null

  return (
    <span
      role="status"
      className="rounded-full bg-amber-50 px-2.5 py-0.5 text-xs font-medium text-amber-900"
    >
      Paused app-wide
    </span>
  )
}
