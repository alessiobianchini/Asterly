import { describe, expect, it } from 'vitest'
import { MESSAGE_PAGE_SIZE } from './hooks/useRoomChat'
import { TRANSCRIPT_MOUNTED_PAGE_LIMIT, transcriptWindow } from './transcriptWindow'

/**
 * The transcript ceiling (#675): loading older pages must never grow the mounted bubbles past
 * TRANSCRIPT_MOUNTED_PAGE_LIMIT pages, while every page the user loads is revealed and no loaded page
 * becomes unreachable.
 */
const CAP = MESSAGE_PAGE_SIZE * TRANSCRIPT_MOUNTED_PAGE_LIMIT

describe('transcriptWindow', () => {
  it('mounts the whole history while it is shorter than the ceiling', () => {
    const w = transcriptWindow({ loaded: 120, slides: 0 })
    expect(w).toMatchObject({ start: 0, end: 120, mountedCount: 120, atNewest: true, atOldest: true })
  })

  it('caps a single loaded page at the newest messages', () => {
    const w = transcriptWindow({ loaded: MESSAGE_PAGE_SIZE, slides: 0 })
    expect(w).toMatchObject({ start: 0, end: MESSAGE_PAGE_SIZE, atNewest: true })
  })

  it('never mounts more than the ceiling, however many pages are loaded', () => {
    for (let slides = 0; slides <= 24; slides++) {
      const w = transcriptWindow({ loaded: MESSAGE_PAGE_SIZE * (slides + 1), slides })
      expect(w.mountedCount).toBeLessThanOrEqual(CAP)
    }
  })

  it('reveals the page it just loaded instead of only fetching it', () => {
    // Second click: 2 pages loaded, the older one is index 0..199 and must be inside the window.
    const w = transcriptWindow({ loaded: MESSAGE_PAGE_SIZE * 2, slides: 1 })
    expect(w.start).toBe(0)
    expect(w.end).toBeLessThanOrEqual(CAP)
    // Tenth click: the newest loaded page is always the first thing the window shows.
    const deep = transcriptWindow({ loaded: MESSAGE_PAGE_SIZE * 10, slides: 9 })
    expect(deep.start).toBe(0)
    expect(deep.atOldest).toBe(true)
  })

  it('keeps one page of context below the newly loaded page', () => {
    const w = transcriptWindow({ loaded: MESSAGE_PAGE_SIZE * 4, slides: 3 })
    expect(w.mountedCount).toBe(CAP)
  })

  it('returns to the tail when the slides go back to zero', () => {
    const w = transcriptWindow({ loaded: MESSAGE_PAGE_SIZE * 6, slides: 0 })
    // Sliding back to zero centres the window on the newest CAP messages, not on the start of the list.
    expect(w).toMatchObject({ start: MESSAGE_PAGE_SIZE * 6 - CAP, end: MESSAGE_PAGE_SIZE * 6, atNewest: true })
  })

  it('pages back toward the newest one page at a time until the oldest loaded page is reached', () => {
    const loaded = MESSAGE_PAGE_SIZE * 5
    const older = transcriptWindow({ loaded, slides: 3 })
    const newer = transcriptWindow({ loaded, slides: 2 })
    expect(older).toMatchObject({ start: 0, atOldest: true, atNewest: false })
    expect(newer.end - older.end).toBe(MESSAGE_PAGE_SIZE)
    expect(newer.atNewest).toBe(false)
  })

  it('clamps so no loaded message is hidden when the history shrinks', () => {
    // e.g. the room was cleared or a refetch returned less than the window the user had slid into.
    const w = transcriptWindow({ loaded: 50, slides: 7 })
    expect(w).toMatchObject({ start: 0, end: 50, atNewest: true, atOldest: true })
  })

  it('treats an empty transcript as a window with nothing mounted', () => {
    expect(transcriptWindow({ loaded: 0, slides: 0 }).mountedCount).toBe(0)
  })
})
