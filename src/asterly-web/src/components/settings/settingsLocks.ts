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
export const LLM_HOSTS_KEY = 'Llm:AllowedEndpointHosts'
export const UPDATES_KEY = 'Updates:Enabled'
export const REMOTE_ACCESS_KEY = 'Access:AllowRemote'
export const AUDIT_EVENT_LOG_KEY = 'Audit:EventLog:Enabled'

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

/** The host an absolute http/https endpoint names, or null when the value is not one. */
function httpUrlHost(value: string): string | null {
  try {
    const url = new URL(value)
    return url.protocol === 'http:' || url.protocol === 'https:' ? url.hostname : null
  } catch {
    return null
  }
}

/**
 * Whether an endpoint address names loopback or a private range (#942). The mirror of
 * `McpCommandPolicy.IsPrivateAddressHost`, kept as the same explicit list of prefixes so neither side can drift into
 * advertising a rule the other does not apply. Text only, no lookup: `http://internal.corp` is not caught here and
 * the copy must never claim it is.
 */
export function isPrivateAddressHost(host: string): boolean {
  // A trailing dot is the root label, not another host (server: McpCommandPolicy.IsPrivateAddressHost, #947).
  const trimmed = host.replace(/^\[|\]$/g, '').replace(/\.$/, '')
  if (trimmed.toLowerCase() === 'localhost') return true
  // RFC 6761 reserves the whole .localhost suffix for loopback, and no resolver is consulted for it. The label
  // boundary matters: "mylocalhost" and "localhost.example.com" are not under it.
  if (trimmed.toLowerCase().endsWith('.localhost')) return true
  // WHATWG and .NET both serialize ::ffff:a.b.c.d with a dotted tail; treat it as the IPv4 it reaches.
  const mapped = /^::ffff:(.+)$/.exec(trimmed.toLowerCase())
  // Lower-cased because the IPv6 word test below is hex-only: IPAddress.TryParse on the server is case-insensitive, so
  // an uppercase literal such as FE80::1 is private there and has to be private here too (#947's CI run is what
  // surfaced the difference - the drift class #930 removed, still live in the address text).
  // The %zone suffix is a scope id, not part of the address: the server's parser accepts and ignores it, so the
  // spelling fe80::1%eth0 names the same link-local host and must get the same answer here.
  const value = (mapped ? mapped[1] : trimmed).toLowerCase().replace(/%.*$/, '')
  const octets = matchIpv4(value)
  if (octets) return isPrivateIpv4Octets(octets[0], octets[1])
  if (value.includes(':')) return isPrivateIpv6(value)
  return false
}

function matchIpv4(value: string): number[] | null {
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(value)
  if (!m) return null
  const octets = m.slice(1).map(Number)
  return octets.some((o) => o > 255) ? null : octets
}

function isPrivateIpv6(text: string): boolean {
  const hex = expandIpv6(text)
  if (!hex) return false
  const bytes = hexToBytes(hex)
  // ::ffff:a.b.c.d spelled in hex is the same address typed in dots, and .NET maps it back to IPv4 before
  // classifying; without this branch the two spellings get opposite answers on the two sides.
  if (bytes.slice(0, 10).every((b) => b === 0) && bytes[10] === 0xff && bytes[11] === 0xff) {
    return isPrivateIpv4Octets(bytes[12], bytes[13])
  }
  // fc00::/7 unique-local, or ::1. "::" (the unspecified address) is deliberately not private, matching the server.
  if ((bytes[0] & 0xfe) === 0xfc) return true
  // fe80::/10 link-local (#947): only reachable from this segment, the IPv6 counterpart of 169.254/16 below.
  if (bytes[0] === 0xfe && (bytes[1] & 0xc0) === 0x80) return true
  return bytes[14] === 0 && bytes[15] === 1 && bytes.slice(0, 14).every((b) => b === 0)
}

function isPrivateIpv4Octets(a: number, b: number): boolean {
  return (
    a === 0 || a === 10 || a === 127 || (a === 169 && b === 254) || (a === 172 && b >= 16 && b <= 31) ||
    (a === 192 && b === 168) ||
    // carrier-grade NAT 100.64/10 (#947): an internal address, not the public internet. 100.63 and 100.128 stay public.
    (a === 100 && b >= 64 && b <= 127)
  )
}

function hexToBytes(hex: string): number[] {
  const bytes: number[] = []
  for (let i = 0; i < hex.length; i += 2) bytes.push(parseInt(hex.slice(i, i + 2), 16))
  return bytes
}

function expandIpv6(text: string): string | null {
  if (!text.includes(':')) return null
  const halves = text.split('::')
  if (halves.length > 2) return null
  const words = (part: string) => (part === '' ? [] : part.split(':').map((g) => g.padStart(4, '0')))
  const head = words(halves[0])
  if (head.some((w) => !/^[0-9a-f]{1,4}$/.test(w))) return null
  if (halves.length === 1) return head.length === 8 ? head.join('') : null
  const tail = words(halves[1])
  if (tail.some((w) => !/^[0-9a-f]{1,4}$/.test(w))) return null
  return head.join('') + '0'.repeat(Math.max(0, (8 - head.length - tail.length) * 4)) + tail.join('')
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
 *
 * The URL sentence is conditioned on `egressRestricted` (#942), which the backend derives from its own resolver: an
 * install that only bounds commands still says a URL is always allowed, and one that also bounds addresses must not
 * promise a save the server would refuse. It names addresses rather than "internal hosts" because classification is
 * textual on both sides - a hostname nobody resolved is not caught.
 */
export function describeMcpAllowlist(allowlist: McpAllowlist, egressRestricted = false): string {
  if (!allowlist) return ''
  const url = egressRestricted
    ? 'An http or https endpoint URL is allowed unless it addresses this machine or a private network.'
    : 'An http or https endpoint URL is always allowed.'
  return allowlist.length === 0
    ? `No MCP commands are allowed, so this server needs an http or https endpoint URL${egressRestricted ? ' outside this machine and private networks' : ''}.`
    : `Your organization allows: ${allowlist.join(', ')}. ${url}`
}

/**
 * Whether saving this endpoint/command would be refused by the MCP policy (#930, extended by #942). The client mirror
 * of `McpCommandPolicy.IsAllowed`, and it must stay as permissive as the server: an empty value is accepted (the
 * server's own blank check), and an absent list restricts nothing, so neither may be advertised as a lock. A URL is
 * accepted unless this install bounds egress and the address it names is loopback or private — matching the server's
 * textual classification, no resolution. Matching is case-insensitive on purpose: the server compares ordinally off
 * Windows, so the risk here is staying silent about a refusal, never blocking a save the endpoint would accept.
 */
export function isRefusedByMcpAllowlist(
  candidate: string,
  allowlist: McpAllowlist,
  egressRestricted = false,
): boolean {
  return mcpRefusalKind(candidate, allowlist, egressRestricted) !== null
}

/**
 * Which refusal a value would meet, or null when the policy accepts it (#942). Splits
 * `isRefusedByMcpAllowlist`'s answer so the editor can name the rule that fired: the two refusals call for opposite
 * advice, and one message covering both tells someone who typed `http://localhost:9000` to enter a URL.
 */
export function mcpRefusalKind(
  candidate: string,
  allowlist: McpAllowlist,
  egressRestricted = false,
): 'command' | 'endpoint' | null {
  if (!allowlist) return null
  const value = candidate.trim()
  if (!value) return null
  const host = httpUrlHost(value)
  if (host !== null) return egressRestricted && isPrivateAddressHost(host) ? 'endpoint' : null
  const token = commandToken(value)
  if (!token) return null
  const wanted = token.toLowerCase()
  return allowlist.some((allowed) => allowed.trim().toLowerCase() === wanted) ? null : 'command'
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
  [LLM_HOSTS_KEY.toLowerCase()]: {
    key: LLM_HOSTS_KEY,
    label: 'LLM endpoint hosts',
    // The refusal the save returns names the allowed hosts, so the card does not repeat a list it cannot keep current.
    reason:
      'Your organization decides which hosts may be used as LLM endpoints. An endpoint on another host cannot be saved or used. Changes apply after the app restarts.',
  },
  [UPDATES_KEY.toLowerCase()]: {
    key: UPDATES_KEY,
    label: 'Update checks',
    // Captured only in the restrictive direction (LockedSettings.Capture): a locked Updates:Enabled means "off here".
    reason: 'Your organization manages updates for this installation, so Asterly does not check for them.',
  },
  [REMOTE_ACCESS_KEY.toLowerCase()]: {
    key: REMOTE_ACCESS_KEY,
    label: 'Remote access',
    // Pinned in the closing direction only (RemoteAccessPolicy): a locked Access:AllowRemote always means "off here".
    reason: 'Your organization does not allow remote access: Asterly only accepts connections from this computer.',
  },
  [AUDIT_EVENT_LOG_KEY.toLowerCase()]: {
    key: AUDIT_EVENT_LOG_KEY,
    label: 'Windows event log forwarding',
    // Forced on only (AuditForwardingPolicy): a locked Audit:EventLog:Enabled always means "forwarded here".
    reason: 'Your organization requires audit entries to be forwarded to the Windows event log. Changes apply after the app restarts.',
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
