import { MESSAGE_PAGE_SIZE } from './hooks/useRoomChat'

/**
 * How many pages of loaded history may be mounted at once (#675). Each "load older" click prepends
 * MESSAGE_PAGE_SIZE bubbles that were never released, so a long room scrolled back grew the DOM without
 * a ceiling. Two pages is the smallest window that still shows the page a user just loaded plus the page
 * they were reading; `e2e/perf.spec.ts` asserts the node budget it implies and `docs/performance.md`
 * records the measurement.
 */
export const TRANSCRIPT_MOUNTED_PAGE_LIMIT = 2

/** Mounted transcript items: `TRANSCRIPT_MOUNTED_PAGE_LIMIT` pages, each the size of one history page. */
export const TRANSCRIPT_MOUNTED_ITEM_LIMIT = MESSAGE_PAGE_SIZE * TRANSCRIPT_MOUNTED_PAGE_LIMIT

export interface TranscriptWindow {
  /** First mounted index in the oldest-first loaded list. */
  start: number
  /** One past the last mounted index; the list slices as `[start, end)`. */
  end: number
  mountedCount: number
  /** True when the newest loaded item is mounted, so a streaming reply is always on screen. */
  atNewest: boolean
  /** True when nothing older is loaded *and* mounted, so "load older" has nothing left to reveal. */
  atOldest: boolean
}

/**
 * The slice of loaded history to mount. `slides` is how many pages the user has paged back from the newest
 * item, so the window stays a constant size and moves toward older messages instead of accumulating them.
 * Only the window's position changes while paging: newly loaded items are inserted above the viewport and
 * an equal number are released below it, which is what lets the browser keep the reading position anchored.
 */
export function transcriptWindow(input: { loaded: number; slides: number }): TranscriptWindow {
  const loaded = Math.max(0, input.loaded)
  const size = Math.min(loaded, TRANSCRIPT_MOUNTED_ITEM_LIMIT)
  const end = Math.min(loaded, Math.max(size, loaded - input.slides * MESSAGE_PAGE_SIZE))
  const start = end - size
  return {
    start,
    end,
    mountedCount: end - start,
    atNewest: end >= loaded,
    atOldest: start <= 0,
  }
}
