import { describe, expect, it } from 'vitest'
import {
  APPROVAL_FLOOR_KEY,
  MCP_ALLOWLIST_KEY,
  TURBO_LOCK_KEY,
  isBelowApprovalFloor,
  isLockedSetting,
  isRefusedByMcpAllowlist,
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
