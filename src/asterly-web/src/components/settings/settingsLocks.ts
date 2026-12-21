import type { ApprovalPolicy } from '../../types/api'

/**
 * The configuration keys the settings UI renders as managed (#830). These strings are the wire contract with
 * `LockedSettings.cs`: the backend reports the keys an administrator pinned against the user-writable
 * "appsettings.user.json", so a lock here is a control that a save would refuse (#829). Nothing is derived
 * client-side, because only the startup capture knows which configuration channel answered a key.
 */
export const APPROVAL_FLOOR_KEY = 'Approval:MinimumPolicy'
export const TURBO_LOCK_KEY = 'TurboMode:Allowed'
export const MCP_ALLOWLIST_KEY = 'Plugins:Mcp:AllowedCommands'

/** What an install that never mentions a policy reports: no floor, which is not the same answer as a floor of None. */
export type ApprovalFloor = ApprovalPolicy | null | undefined

/**
 * Whether a key is in the locked list. Case-insensitive like `LockedSettings.IsLocked`, so a casing change on the
 * wire cannot silently drop the row. An unloaded answer is "not locked": a control nobody told the UI anything about
 * must not be advertised as managed, which is why callers pass `null` while a read is pending or failed and render
 * nothing rather than guessing in either direction.
 */
export function isLockedSetting(lockedKeys: string[] | null | undefined, key: string): boolean {
  if (!lockedKeys) return false
  const wanted = key.toLowerCase()
  return lockedKeys.some((locked) => locked.toLowerCase() === wanted)
}

/** Ordered weakest -> strongest, matching the backend `ApprovalPolicy` enum (`types/api.ts:1`). */
export const APPROVAL_POLICY_ORDER: ApprovalPolicy[] = ['None', 'CriticalOnly', 'Always']

/**
 * Whether a candidate policy is refused by the effective floor. The comparison is the client mirror of the
 * server-side clamp, so the UI must never grey out a choice the save endpoint would have accepted: a floor of
 * `CriticalOnly` still allows `Always`. `null`/`undefined` means this install sets no floor at all (#881), which
 * leaves every choice available - it is not the weakest floor, it is the absence of one.
 */
export function isBelowApprovalFloor(candidate: ApprovalPolicy, floor: ApprovalFloor): boolean {
  if (!floor) return false
  return APPROVAL_POLICY_ORDER.indexOf(candidate) < APPROVAL_POLICY_ORDER.indexOf(floor)
}

/** How each locked setting is explained to the user: what is managed and why it is not theirs to change. */
export interface LockedSettingCopy {
  key: string
  label: string
  reason: string
}

// Keyed lowercase because describeLockedSetting looks up by the lowercased key, the same way isLockedSetting matches.
const LOCKED_SETTING_COPY: Record<string, LockedSettingCopy> = {
  [APPROVAL_FLOOR_KEY.toLowerCase()]: {
    key: APPROVAL_FLOOR_KEY,
    label: 'Approval policy',
    reason: 'Your organization sets the minimum approval policy for bots.',
  },
  [TURBO_LOCK_KEY.toLowerCase()]: {
    key: TURBO_LOCK_KEY,
    label: 'Turbo Mode',
    // `LockedSettings.Capture` adds this key only in the restrictive direction (LockedSettings.cs:47-50),
    // so a locked TurboMode:Allowed always means "off here", never "on and unchangeable".
    reason: 'Your organization does not allow Turbo Mode in this installation.',
  },
  [MCP_ALLOWLIST_KEY.toLowerCase()]: {
    key: MCP_ALLOWLIST_KEY,
    label: 'MCP command allowlist',
    reason: 'Your organization sets which MCP commands may be run.',
  },
}

/**
 * Copy for a locked key. An unknown key still renders as managed with the key itself as the description, so a new
 * backend policy is visible rather than silently unlabelled - the lock is the fact, the friendly name is a nicety.
 */
export function describeLockedSetting(key: string): LockedSettingCopy {
  const known = LOCKED_SETTING_COPY[key.toLowerCase()]
  // Keys arrive with the backend's casing; the table is keyed lowercase so the lookup cannot miss on a casing drift.
  return known ?? { key, label: key, reason: `Managed by your organization (${key}).` }
}

/** Sorts and de-duplicates the locked keys for the summary list, so the order does not depend on the wire. */
export function lockedSettingCopies(lockedKeys: string[] | null | undefined): LockedSettingCopy[] {
  if (!lockedKeys) return []
  const seen = new Set<string>()
  const unique: string[] = []
  for (const key of lockedKeys) {
    const id = key.toLowerCase()
    if (!seen.has(id)) {
      seen.add(id)
      unique.push(key)
    }
  }
  return unique.sort((a, b) => a.localeCompare(b)).map(describeLockedSetting)
}
