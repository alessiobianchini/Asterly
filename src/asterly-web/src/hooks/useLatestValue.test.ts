import { act, renderHook } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { useLatestValue } from './useLatestValue'

describe('useLatestValue', () => {
  it('holds the value from the latest render, not the one that created the callback', () => {
    const { result, rerender } = renderHook(({ value }) => useLatestValue(value), {
      initialProps: { value: ['a'] },
    })
    const first = result.current

    rerender({ value: ['a', 'b'] })

    expect(result.current).toBe(first)
    expect(result.current.current).toEqual(['a', 'b'])
  })

  it('holds the initial value before any re-render', () => {
    const { result } = renderHook(() => useLatestValue(7))
    act(() => undefined)
    expect(result.current.current).toBe(7)
  })
})
