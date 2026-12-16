import { describe, expect, it } from 'vitest'

import { findLiterals, removeComments, scanFileText } from './audit-tokens.mjs'

// Deterministic guards for issue 572: prose issue references in comments must not
// fail the release gate, while real style literals must keep failing.

describe('audit-tokens comment handling', () => {
  it('ignores an issue reference in a line comment', () => {
    expect(scanFileText('  // The slide waits for the request (issue 687), see also #570\n')).toEqual([])
  })

  it('ignores references inside JSX block comments', () => {
    expect(scanFileText('  {/* spacing reviewed after issue 566 and #562 */}\n')).toEqual([])
  })

  it('ignores references inside multi-line block comments', () => {
    expect(scanFileText('/*\n * Regression from #570\n */\n')).toEqual([])
  })

  it('does not treat // inside a string as the start of a comment', () => {
    expect(scanFileText("const url = 'https://api.example.com' // trailing ref #141\n")).toEqual([])
  })

  it('still flags code on a line that ends with a comment', () => {
    expect(scanFileText('return <p className="text-[13px]">x</p> // note for #675\n')).toEqual([
      { line: 1, token: '13px', kind: 'length' },
    ])
  })

  it('carries block comment state across lines', () => {
    expect(removeComments('/* start #570', false)).toEqual({ code: '', inBlockComment: true })
    expect(removeComments(' still comment */ const a = "#abc"', true)).toEqual({
      code: ' const a = "#abc"',
      inBlockComment: false,
    })
    expect(scanFileText('/*\nconst a = "#abc"\n*/\n')).toEqual([])
    expect(scanFileText('/* open\nstill comment */ const a = "#abc"\n')).toEqual([
      { line: 2, token: '#abc', kind: 'color' },
    ])
  })
})

describe('audit-tokens literal detection (must not weaken)', () => {
  it('flags a hex color in code', () => {
    expect(scanFileText("const bg = '#ff0000'\n")).toEqual([
      { line: 1, token: '#ff0000', kind: 'color' },
    ])
  })

  it('flags rgba() and px lengths', () => {
    expect(findLiterals('border: rgba(0, 0, 0, .4) 12px solid')).toEqual([
      { token: '12px', kind: 'length' },
      { token: 'rgba(', kind: 'color' },
    ])
  })

  it('flags rem lengths', () => {
    expect(findLiterals('padding: 1.5rem')).toEqual([{ token: '1.5rem', kind: 'length' }])
  })
})
