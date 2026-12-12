import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useChatAutoScroll } from './useChatAutoScroll'

function Conversation({ text = 'Hello', roomId = 'room-1' }) {
  const { viewportRef, contentRef, handleScroll, scrollToBottom, isFollowing } = useChatAutoScroll(roomId)
  return (
    <>
      <main ref={viewportRef} onScroll={handleScroll}>
        <div ref={contentRef}>{text}</div>
      </main>
      {!isFollowing && <button onClick={scrollToBottom}>Scroll to bottom</button>}
    </>
  )
}

function setMetrics() {
  const viewport = screen.getByRole('main')
  Object.defineProperties(viewport, {
    scrollHeight: { configurable: true, value: 1000 },
    clientHeight: { configurable: true, value: 400 },
  })
  viewport.scrollTop = 600
  return viewport
}

afterEach(() => vi.unstubAllGlobals())

describe('chat auto-scroll', () => {
  it('follows new messages and streaming growth without smooth scrolling', () => {
    const { rerender } = render(<Conversation />)
    const viewport = setMetrics()
    Object.defineProperty(viewport, 'scrollHeight', { value: 1200 })
    rerender(<Conversation text="New assistant message" />)
    expect(viewport.scrollTop).toBe(1200)
    Object.defineProperty(viewport, 'scrollHeight', { value: 1400 })
    rerender(<Conversation text="New assistant message with more streamed tokens" />)
    expect(viewport.scrollTop).toBe(1400)
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })

  it('pauses 200px above the bottom and resumes at the inclusive 50px threshold', () => {
    const { rerender } = render(<Conversation />)
    const viewport = setMetrics()
    viewport.scrollTop = 400
    fireEvent.scroll(viewport)
    expect(screen.getByRole('button', { name: 'Scroll to bottom' })).toBeInTheDocument()
    rerender(<Conversation text="More tokens while reading history" />)
    expect(viewport.scrollTop).toBe(400)
    viewport.scrollTop = 549
    fireEvent.scroll(viewport)
    expect(screen.getByRole('button')).toBeInTheDocument()
    viewport.scrollTop = 550
    fireEvent.scroll(viewport)
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
    Object.defineProperty(viewport, 'scrollHeight', { value: 1200 })
    rerender(<Conversation text="Following again" />)
    expect(viewport.scrollTop).toBe(1200)
  })

  it('resumes immediately when the scroll-to-bottom control is activated', () => {
    render(<Conversation />)
    const viewport = setMetrics()
    viewport.scrollTop = 200
    fireEvent.scroll(viewport)
    fireEvent.click(screen.getByRole('button'))
    expect(viewport.scrollTop).toBe(1000)
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })

  it('starts following again when switching rooms', () => {
    const { rerender } = render(<Conversation />)
    const viewport = setMetrics()
    viewport.scrollTop = 0
    fireEvent.scroll(viewport)
    rerender(<Conversation roomId="room-2" />)
    expect(viewport.scrollTop).toBe(1000)
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })

  it('follows content resizes only while pinned and disconnects on unmount', () => {
    let onResize: () => void = () => {}
    const disconnect = vi.fn()
    vi.stubGlobal('ResizeObserver', class {
      constructor(callback: () => void) { onResize = callback }
      observe() {}
      disconnect = disconnect
    })
    const { unmount } = render(<Conversation />)
    const viewport = setMetrics()
    Object.defineProperty(viewport, 'scrollHeight', { value: 1200 })
    act(() => onResize())
    expect(viewport.scrollTop).toBe(1200)
    viewport.scrollTop = 0
    fireEvent.scroll(viewport)
    act(() => onResize())
    expect(viewport.scrollTop).toBe(0)
    unmount()
    expect(disconnect).toHaveBeenCalled()
  })
})
