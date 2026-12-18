import { useRef } from 'react'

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

  // Assigned during render, not in an effect: `action` can settle from a promise, and a
  // passive effect may not have flushed yet, so an effect-written ref would read the
  // previous array. Writing a ref in render is the documented exception to that rule.
  // eslint-disable-next-line react/refs
  ref.current = value

  return ref
}
