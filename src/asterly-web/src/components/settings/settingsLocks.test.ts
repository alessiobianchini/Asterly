import { describe, expect, it } from 'vitest'
import {
  APPROVAL_FLOOR_KEY,
  MCP_ALLOWLIST_KEY,
  TURBO_LOCK_KEY,
  isBelowApprovalFloor,
  isLockedSetting,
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
