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

/**
 * What an allowlist publishes: the commands an organization allows, or `null` when this install does not lock the
 * allowlist at all (#930). `null` and `[]` are deliberately different answers - the first restricts no command, the
 * second refuses every stdio command - and only the backend's resolver knows which one applies, so the client never
 * derives it from `lockedKeys`.
 */
export type McpAllowlist = string[] | null | undefined

function absoluteHttpUrl(value: string): boolean {
  try {
    const url = new URL(value)
    return url.protocol === 'http:' || url.protocol === 'https:'
  } catch {
    return false
  }
}

/**
 * The executable a command line would launch: the first token, quotes honoured. The mirror of the server's
 * `McpPluginProvider.SplitCommandLine` for the single element the policy compares (`McpCommandPolicy.cs:35-37`).
 */
function commandToken(value: string): string {
  const text = value.trim()
  const quote = text[0] === '"' || text[0] === "'" ? text[0] : null
  if (quote) {
    const end = text.indexOf(quote, 1)
    return end > 0 ? text.slice(1, end) : text.slice(1)
  }
  const space = text.search(/\s/)
  return space === -1 ? text : text.slice(0, space)
}

/**
 * What the editor says while the user is still typing (#930, UX spec point 1): the allowed commands as a positive
 * statement, never an error. A refusal is only ever the user's next step, not a verdict on a half-typed value -
 * `np` becomes `npx`, so an error on every keystroke is unanswerable. An absent list renders nothing at all.
 */
export function describeMcpAllowlist(allowlist: McpAllowlist): string {
  if (!allowlist) return ''
  return allowlist.length === 0
    ? 'No MCP commands are allowed, so this server needs an http or https endpoint URL.'
    : `Your organization allows: ${allowlist.join(', ')}. An http or https endpoint URL is always allowed.`
}

/**
 * Whether saving this endpoint/command would be refused by a locked MCP allowlist (#930). The client mirror of
 * `McpCommandPolicy.IsAllowed`, and it must stay as permissive as the server: an empty value and any absolute
 * http/https URL are accepted regardless of the list, and an absent list restricts nothing, so none of those may be
 * advertised as a lock. Matching is case-insensitive on purpose - the server compares ordinally off Windows, so the
 * risk here is staying silent about a refusal, never blocking a save the endpoint would have accepted.
 */
export function isRefusedByMcpAllowlist(candidate: string, allowlist: McpAllowlist): boolean {
  if (!allowlist) return false
  const value = candidate.trim()
  if (!value) return false
  if (absoluteHttpUrl(value)) return false
  const token = commandToken(value)
  if (!token) return false
  const wanted = token.toLowerCase()
  return !allowlist.some((allowed) => allowed.trim().toLowerCase() === wanted)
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
    // The lock is captured once at startup (AsterlyHost.cs:112,126), so an admin lifting it takes effect on restart.
    reason: 'Your organization sets which MCP commands may be run. Changes apply after the app restarts.',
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
