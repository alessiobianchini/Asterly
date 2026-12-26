import { describe, expect, it } from 'vitest'

// Issue 925: storage written by one test must not be visible to the next one. The two tests below depend on running in
// order within this file; the second only passes when test-setup.ts resets storage between tests.
describe('test-setup storage reset', () => {
  it('writes a key to localStorage and sessionStorage', () => {
    localStorage.setItem('turbo-banner-hidden-room-1', '1')
    sessionStorage.setItem('probe', '1')
    expect(localStorage.getItem('turbo-banner-hidden-room-1')).toBe('1')
  })

  it('starts the next test with empty storage', () => {
    expect(localStorage.length).toBe(0)
    expect(sessionStorage.length).toBe(0)
  })
})
