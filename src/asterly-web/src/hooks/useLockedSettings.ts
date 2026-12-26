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
  /**
   * The MCP commands the organization allows, or null when the allowlist is not locked (#930). Kept separate from
   * `lockedKeys` because the two answer different questions: the key list says a setting is managed, this says which
   * commands a save would accept — and an unlocked install answers `null`, never `[]`.
   */
  mcpAllowedCommands: string[] | null
  /**
   * Whether this install also bounds where an MCP endpoint may point (#942). Read from the backend rather than
   * implied by `mcpAllowedCommands`, because the two are different answers: a locked command list that the
   * administrator explicitly relaxed for private endpoints still restricts commands and not addresses, and copy
   * built from the list alone would refuse a URL the save endpoint accepts.
   */
  mcpEgressRestricted: boolean
  /** A read still in flight. Surfaces say so instead of rendering a control that looks plainly editable (#830). */
  pending: boolean
  /** The read resolved successfully. Stays false on a rejection, where `failed` is the honest answer. */
  loaded: boolean
  failed: boolean
  isLocked: (key: string) => boolean
  retry: () => void
}

export function useLockedSettings(): LockedSettingsState {
  const [lockedKeys, setLockedKeys] = useState<string[] | null>(null)
  const [approvalFloor, setApprovalFloor] = useState<ApprovalPolicy | null>(null)
  const [mcpAllowedCommands, setMcpAllowedCommands] = useState<string[] | null>(null)
  const [mcpEgressRestricted, setMcpEgressRestricted] = useState(false)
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
        setMcpAllowedCommands(settings.mcpAllowedCommands ?? null)
        setMcpEgressRestricted(settings.mcpEgressRestricted ?? false)
        setLoaded(true)
        setFailed(false)
      })
      .catch(() => {
        if (cancelled) return
        // Nothing is claimed about the install, and nothing is denied either: the surfaces show the warning.
        // The allowlist stays null here on purpose - a failed read must not render a warning the backend never set,
        // and must not imply "restricts nothing" either; `failed` is what surfaces act on (#930, review finding 3).
        setLockedKeys([])
        setApprovalFloor(null)
        setMcpAllowedCommands(null)
        setMcpEgressRestricted(false)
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

  return {
    lockedKeys,
    approvalFloor,
    mcpAllowedCommands,
    mcpEgressRestricted,
    loaded,
    failed,
    pending,
    isLocked,
    retry,
  }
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
