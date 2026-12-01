import { describe, expect, it } from 'vitest'
import { findDuplicateName, getDuplicateNameIds } from './settingsValidation'

const entries = [
  { id: 'one', name: 'Alpha' },
  { id: 'two', name: 'Beta' },
  { id: 'three', name: ' alpha ' },
]

describe('settings duplicate names', () => {
  it('finds case-insensitive, trimmed conflicts and excludes the edited entry', () => {
    expect(findDuplicateName(entries, ' ALPHA ', 'one')?.id).toBe('three')
    expect(findDuplicateName(entries, 'Beta', 'two')).toBeNull()
    expect(findDuplicateName(entries, 'Gamma')).toBeNull()
  })

  it('marks every entry involved in an existing duplicate', () => {
    expect(getDuplicateNameIds(entries)).toEqual(new Set(['one', 'three']))
  })
})
