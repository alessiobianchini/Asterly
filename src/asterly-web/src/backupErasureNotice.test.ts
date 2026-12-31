import { describe, expect, it } from 'vitest'
import { backupCopiesKeptNotice } from './backupErasureNotice'

// Issue 1071: a delete that could not erase every backup copy has to say so, in the same words on
// every surface. The count comes straight from the server, so singular and plural must both be right.
describe('backupCopiesKeptNotice', () => {
  it('is silent when nothing survived the erasure', () => {
    expect(backupCopiesKeptNotice(0)).toBeNull()
    expect(backupCopiesKeptNotice(-1)).toBeNull()
  })

  it('reads as one copy for a count of one', () => {
    expect(backupCopiesKeptNotice(1)).toBe(
      '1 backup copy could not be deleted. What you deleted is still readable in it.',
    )
  })

  it('reads as several copies above one, and never as a singular', () => {
    expect(backupCopiesKeptNotice(2)).toBe(
      '2 backup copies could not be deleted. What you deleted is still readable in them.',
    )
    expect(backupCopiesKeptNotice(12)).toContain('12 backup copies')
  })
})
