import { act, renderHook } from '@testing-library/react'
import { beforeEach, describe, expect, it } from 'vitest'
import { useTurboBannerHidden } from './useTurboBannerHidden'

describe('useTurboBannerHidden', () => {
  beforeEach(() => localStorage.clear())

  it('shows the banner until the user hides it', () => {
    const { result } = renderHook(() => useTurboBannerHidden('room-a'))
    expect(result.current.hidden).toBe(false)

    act(() => result.current.hide())
    expect(result.current.hidden).toBe(true)
  })

  it('remembers the choice per room and across reloads', () => {
    const first = renderHook(() => useTurboBannerHidden('room-a'))
    act(() => first.result.current.hide())
    first.unmount()

    expect(renderHook(() => useTurboBannerHidden('room-a')).result.current.hidden).toBe(true)
    expect(renderHook(() => useTurboBannerHidden('room-b')).result.current.hidden).toBe(false)
  })

  it('follows the room when the active room changes', () => {
    const { result, rerender } = renderHook(({ id }) => useTurboBannerHidden(id), { initialProps: { id: 'room-a' } })
    act(() => result.current.hide())
    rerender({ id: 'room-b' })
    expect(result.current.hidden).toBe(false)
    rerender({ id: 'room-a' })
    expect(result.current.hidden).toBe(true)
  })

  it('shows the banner again after show()', () => {
    const { result } = renderHook(() => useTurboBannerHidden('room-a'))
    act(() => result.current.hide())
    act(() => result.current.show())
    expect(result.current.hidden).toBe(false)
    expect(localStorage.length).toBe(0)
  })

  it('treats unavailable storage as not hidden', () => {
    const original = Storage.prototype.getItem
    Storage.prototype.getItem = () => { throw new Error('blocked') }
    try {
      expect(renderHook(() => useTurboBannerHidden('room-a')).result.current.hidden).toBe(false)
    } finally {
      Storage.prototype.getItem = original
    }
  })
})
