import { useCallback, useEffect, useState } from 'react'
import { fetchAppSettings } from '../api/client'
import type { ApprovalPolicy } from '../types/api'
import { APPROVAL_FLOOR_KEY, MCP_ALLOWLIST_KEY, TURBO_LOCK_KEY, isLockedSetting } from '../components/settings/settingsLocks'

/**
 * Which settings an administrator pinned (#830). The answer belongs to the backend's startup capture of the
 * configuration channels that hold against `appsettings.user.json`, so it is read, never derived here - a client-side
 * guess would call a key the user can edit "managed" and hide a lock that does exist.
 *
 * `failed` is reported instead of swallowed. A read that errored knows nothing, so a surface must not present a
 * control as plainly editable: it says the managed state is unavailable and offers a retry.
 */
export interface LockedSettingsState {
  /** `null` while the read has not answered: an empty array only ever means the backend said "nothing is locked". */
  lockedKeys: string[] | null
  approvalFloor: ApprovalPolicy | null
  /** The read resolved: an empty `lockedKeys` is then the honest "this install locks nothing" answer. */
  loaded: boolean
  failed: boolean
  /** A read still in flight. Surfaces say so instead of rendering a control that looks plainly editable (#830). */
  pending: boolean
  isLocked: (key: string) => boolean
  retry: () => void
}

export function useLockedSettings(): LockedSettingsState {
  const [lockedKeys, setLockedKeys] = useState<string[] | null>(null)
  const [approvalFloor, setApprovalFloor] = useState<ApprovalPolicy | null>(null)
  const [loaded, setLoaded] = useState(false)
  const [failed, setFailed] = useState(false)
  const [reloadKey, setReloadKey] = useState(0)

  useEffect(() => {
    let cancelled = false
    // Promise.resolve().then keeps a synchronous throw inside the client (a mis-stubbed module in a test,
    // an uninitialised config) on the rejection path: it must land as "failed", not as a crash in the effect.
    void Promise.resolve()
      .then(() => fetchAppSettings())
      .then((settings) => {
        if (cancelled) return
        setLockedKeys(settings.lockedKeys ?? [])
        setApprovalFloor(settings.approvalEffectiveMinimumPolicy ?? null)
        setLoaded(true)
        setFailed(false)
      })
      .catch(() => {
        if (cancelled) return
        // Nothing is claimed about the install, and nothing is denied either: the surfaces show the warning.
        setLockedKeys([])
        setApprovalFloor(null)
        setLoaded(false)
        setFailed(true)
      })
    return () => {
      cancelled = true
    }
  }, [reloadKey])

  const retry = useCallback(() => setReloadKey((key) => key + 1), [])
  const isLocked = useCallback((key: string) => isLockedSetting(lockedKeys, key), [lockedKeys])
  const pending = !loaded && !failed

  return { lockedKeys, approvalFloor, loaded, failed, pending, isLocked, retry }
}

/** Convenience accessors for the three settings that can be locked today, so no surface hardcodes a string. */
export function approvalFloorIsLocked(state: LockedSettingsState): boolean {
  return state.isLocked(APPROVAL_FLOOR_KEY)
}

export function turboModeIsLocked(state: LockedSettingsState): boolean {
  return state.isLocked(TURBO_LOCK_KEY)
}

export function mcpAllowlistIsLocked(state: LockedSettingsState): boolean {
  return state.isLocked(MCP_ALLOWLIST_KEY)
}
