import { useEffect, useRef } from 'react'

/**
 * A ref that always holds the latest value, readable from a callback that runs long
 * after the render that created it.
 *
 * `confirm({ action })` resolves whenever the user answers, which can be after a
 * background refresh has replaced the list the enclosing render saw. Writing back a
 * collection built from that render-time array resurrects deleted rows and drops
 * added ones, so an `action` must resolve against `ref.current` instead.
 */
export function useLatestValue<T>(value: T): { readonly current: T } {
  const ref = useRef(value)

  useEffect(() => {
    ref.current = value
  }, [value])

  return ref
}
