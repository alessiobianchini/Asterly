import { describe, expect, it } from 'vitest'
import {
  APPROVAL_FLOOR_KEY,
  MCP_ALLOWLIST_KEY,
  TURBO_LOCK_KEY,
  isBelowApprovalFloor,
  isLockedSetting,
  isPrivateAddressHost,
  isRefusedByMcpAllowlist,
  mcpRefusalKind,
  describeMcpAllowlist,
} from './settingsLocks'

describe('locked settings contract (#830)', () => {
  it('names the same configuration keys the backend reports', () => {
    // These strings are the wire contract with LockedSettings.cs. A typo here silently drops the pill,
    // so the literals are asserted rather than compared to themselves.
    expect(APPROVAL_FLOOR_KEY).toBe('Approval:MinimumPolicy')
    expect(TURBO_LOCK_KEY).toBe('TurboMode:Allowed')
    expect(MCP_ALLOWLIST_KEY).toBe('Plugins:Mcp:AllowedCommands')
  })

  it('matches a locked key without depending on its casing', () => {
    expect(isLockedSetting(['approval:minimumpolicy'], APPROVAL_FLOOR_KEY)).toBe(true)
    expect(isLockedSetting(['TurboMode:Allowed'], APPROVAL_FLOOR_KEY)).toBe(false)
  })

  it('treats an unloaded or empty answer as "no lock", never as a lock', () => {
    expect(isLockedSetting(null, APPROVAL_FLOOR_KEY)).toBe(false)
    expect(isLockedSetting(undefined, APPROVAL_FLOOR_KEY)).toBe(false)
    expect(isLockedSetting([], APPROVAL_FLOOR_KEY)).toBe(false)
  })

  it('refuses only the choices below the floor', () => {
    expect(isBelowApprovalFloor('None', 'CriticalOnly')).toBe(true)
    expect(isBelowApprovalFloor('None', 'Always')).toBe(true)
    expect(isBelowApprovalFloor('CriticalOnly', 'Always')).toBe(true)
    expect(isBelowApprovalFloor('CriticalOnly', 'CriticalOnly')).toBe(false)
    expect(isBelowApprovalFloor('Always', 'Always')).toBe(false)
  })

  it('leaves every choice available when the install restricts nothing', () => {
    // null is "no floor at all", which is a different answer from a floor of None (#881). Both must
    // keep the dropdown fully usable, or an unrestricted install would look governed.
    expect(isBelowApprovalFloor('None', null)).toBe(false)
    expect(isBelowApprovalFloor('None', undefined)).toBe(false)
    expect(isBelowApprovalFloor('None', 'None')).toBe(false)
  })
})

describe('MCP allowlist mirror (#930)', () => {
  it('refuses a stdio command outside the list and accepts one inside it', () => {
    expect(isRefusedByMcpAllowlist('npx @evil/server', ['node'])).toBe(true)
    expect(isRefusedByMcpAllowlist('npx @modelcontextprotocol/server', ['npx'])).toBe(false)
  })

  it('refuses every command when the organization publishes an empty list', () => {
    // `[]` is the registry-missing/rejected answer on the server (MachinePolicy.cs:81,104): restrictive, not absent.
    expect(isRefusedByMcpAllowlist('npx anything', [])).toBe(true)
  })

  it('restricts nothing when the allowlist is absent, which is not the same answer as an empty one', () => {
    expect(isRefusedByMcpAllowlist('npx anything', null)).toBe(false)
    expect(isRefusedByMcpAllowlist('npx anything', undefined)).toBe(false)
  })

  it('never blocks what the server accepts: blank values and absolute http(s) endpoints', () => {
    // McpCommandPolicy.IsAllowed returns true for these regardless of the list (:17-20, :23-27).
    expect(isRefusedByMcpAllowlist('', ['node'])).toBe(false)
    expect(isRefusedByMcpAllowlist('   ', ['node'])).toBe(false)
    expect(isRefusedByMcpAllowlist('https://mcp.example.com/sse', ['node'])).toBe(false)
    expect(isRefusedByMcpAllowlist('http://localhost:3000', ['node'])).toBe(false)
  })

  it('matches the command token case-insensitively, never the whole command line', () => {
    expect(isRefusedByMcpAllowlist('NPX server', ['npx'])).toBe(false)
    expect(isRefusedByMcpAllowlist('node ./npx-runner.js', ['npx'])).toBe(true)
  })

  it('honours a quoted executable path, like the server tokenizer', () => {
    expect(isRefusedByMcpAllowlist('"C:\\Program Files\\Tool\\run.exe" --arg', ['C:\\Program Files\\Tool\\run.exe'])).toBe(false)
    expect(isRefusedByMcpAllowlist('"C:\\Other\\run.exe"', ['C:\\Program Files\\Tool\\run.exe'])).toBe(true)
  })

  it('splits which MCP rule a value would trip (#942)', () => {
    expect(mcpRefusalKind('npx anything', ['node'])).toBe('command')
    expect(mcpRefusalKind('http://192.168.1.5:9000/mcp', ['npx'], true)).toBe('endpoint')
    // Without the egress rule the same URL is exactly what #941 tells the user to type.
    expect(mcpRefusalKind('http://192.168.1.5:9000/mcp', ['npx'], false)).toBe(null)
    expect(mcpRefusalKind('npx server', ['npx'], true)).toBe(null)
    expect(mcpRefusalKind('npx server', null, true)).toBe(null)
  })

  it('states the allowlist as a positive hint, and nothing at all when there is none', () => {
    // The typing hint must never read as an error (#930, UX spec 1), and an unlocked install renders no copy.
    expect(describeMcpAllowlist(['npx', 'node'])).toBe(
      'Your organization allows: npx, node. An http or https endpoint URL is always allowed.',
    )
    expect(describeMcpAllowlist([])).toBe(
      'No MCP commands are allowed, so this server needs an http or https endpoint URL.',
    )
    expect(describeMcpAllowlist(null)).toBe('')
    expect(describeMcpAllowlist(undefined)).toBe('')
  })
})

describe('MCP endpoint address mirror (#942)', () => {
  // The same spellings McpCommandPolicyTests asserts against the server. Two lists that each know "private" is how
  // #930 drifted, so any address added on one side has to appear here too.
  const privateAddresses = [
    'localhost',
    'LOCALHOST',
    '127.0.0.1',
    '127.1.2.3',
    '::1',
    '0:0:0:0:0:0:0:1',
    '10.1.2.3',
    '172.16.5.4',
    '172.31.255.255',
    '192.168.0.9',
    '169.254.169.254',
    '0.0.0.0',
    '::ffff:127.0.0.1',
    'fc00::1',
    'fd12:3456::7',
    // 169.254/16 is link-local as a whole, not only the metadata address; 169.253 and 169.255 are public.
    '169.254.0.1',
    // #947: the same addresses spelled another way - the root label, the .localhost subdomain rule (RFC 6761),
    // IPv6 link-local fe80::/10, and carrier-grade NAT 100.64/10.
    'localhost.',
    'LOCALHOST.',
    '127.0.0.1.',
    'print-server.localhost',
    'Printer.LOCALHOST',
    'fe80::1',
    'fe80::1%eth0',
    'FE80:1234::5',
    '100.64.0.1',
    '100.127.255.255',
  ]

  const publicAddresses = [
    'example.com',
    'internal.corp',
    '172.15.0.1',
    '172.32.0.1',
    '169.255.0.1',
    '8.8.8.8',
    '::',
    // #947 boundaries: outside 100.64/10, and a name that merely ends in the letters "localhost".
    '100.63.255.255',
    '100.128.0.1',
    'mylocalhost',
    'localhost.example.com',
  ]

  it.each(privateAddresses)('classifies % as this machine or a private network', (host) => {
    expect(isPrivateAddressHost(host)).toBe(true)
  })

  it.each(publicAddresses)('leaves % alone, including names it cannot resolve', (host) => {
    expect(isPrivateAddressHost(host)).toBe(false)
  })

  it('refuses a private endpoint only when the install says it does', () => {
    expect(isRefusedByMcpAllowlist('http://[::1]:9000/mcp', ['npx'], true)).toBe(true)
    expect(isRefusedByMcpAllowlist('http://127.0.0.1/mcp', [], true)).toBe(true)
    expect(isRefusedByMcpAllowlist('https://mcp.example.com/mcp', ['npx'], true)).toBe(false)
    expect(isRefusedByMcpAllowlist('http://localhost:9000/mcp', ['npx'], false)).toBe(false)
  })

  it('describes the URL rule the way the install actually applies it', () => {
    expect(describeMcpAllowlist(['npx'], true)).toBe(
      'Your organization allows: npx. An http or https endpoint URL is allowed unless it addresses this machine or a private network.',
    )
    expect(describeMcpAllowlist([], true)).toBe(
      'No MCP commands are allowed, so this server needs an http or https endpoint URL outside this machine and private networks.',
    )
  })
})
