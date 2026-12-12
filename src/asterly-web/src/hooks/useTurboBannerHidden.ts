import { useCallback, useState } from 'react'

const keyFor = (roomId: string) => `turbo-banner-hidden-${roomId}`

function read(roomId: string): boolean {
  try {
    return localStorage.getItem(keyFor(roomId)) === '1'
  } catch {
    return false
  }
}

/**
 * Whether the user hid the Turbo warning strip in this room. The header's Turbo toggle stays as the indicator, so
 * hiding the strip never hides that Turbo is on. The choice is kept per room in localStorage.
 */
export function useTurboBannerHidden(roomId: string) {
  const [state, setState] = useState(() => ({ roomId, hidden: read(roomId) }))
  // Re-read when the active room changes, during render rather than in an effect.
  if (state.roomId !== roomId) setState({ roomId, hidden: read(roomId) })

  const hide = useCallback(() => {
    try { localStorage.setItem(keyFor(roomId), '1') } catch { /* storage unavailable: hidden for this visit only */ }
    setState({ roomId, hidden: true })
  }, [roomId])

  const show = useCallback(() => {
    try { localStorage.removeItem(keyFor(roomId)) } catch { /* ignore */ }
    setState({ roomId, hidden: false })
  }, [roomId])

  return { hidden: state.roomId === roomId ? state.hidden : read(roomId), hide, show }
}
