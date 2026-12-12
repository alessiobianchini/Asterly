import { useLayoutEffect, useRef, useState } from 'react'

export function useChatAutoScroll(roomId: string | null) {
  const viewportRef = useRef<HTMLElement | null>(null)
  const contentRef = useRef<HTMLDivElement | null>(null)
  const followingRef = useRef(true)
  const [scrollState, setScrollState] = useState({ roomId, isFollowing: true })
  if (scrollState.roomId !== roomId) {
    setScrollState({ roomId, isFollowing: true })
  }

  function scrollToBottom() {
    followingRef.current = true
    setScrollState({ roomId, isFollowing: true })
    if (viewportRef.current) {
      // Immediate scrolling avoids queued animations and token-stream flicker.
      viewportRef.current.scrollTop = viewportRef.current.scrollHeight
    }
  }

  function handleScroll() {
    const viewport = viewportRef.current
    if (!viewport) return
    const following = viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop <= 50
    followingRef.current = following
    setScrollState((previous) => previous.roomId === roomId && previous.isFollowing === following
      ? previous
      : { roomId, isFollowing: following })
  }

  useLayoutEffect(() => {
    followingRef.current = true
  }, [roomId])

  useLayoutEffect(() => {
    if (followingRef.current && viewportRef.current) {
      viewportRef.current.scrollTop = viewportRef.current.scrollHeight
    }
  })

  useLayoutEffect(() => {
    const viewport = viewportRef.current
    const content = contentRef.current
    if (!viewport || !content || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => {
      if (followingRef.current) viewport.scrollTop = viewport.scrollHeight
    })
    observer.observe(content)
    observer.observe(viewport)
    return () => observer.disconnect()
  }, [])

  return {
    viewportRef,
    contentRef,
    isFollowing: scrollState.isFollowing,
    handleScroll,
    scrollToBottom,
  }
}
