import { expect, test, type Page } from '@playwright/test'

// Issue 607: the performance baseline for long chats. This spec measures the *frontend* cost of a room holding
// TOTAL_MESSAGES messages. The API is mocked (no backend, no LLM), so every number here is purely what the transcript
// costs the browser - which is what "the transcript is not virtualised" is about.
//
// Premise this documents (observed in src/asterly-web/src/hooks/useRoomChat.ts): the initial history load is capped at
// one page (MESSAGE_PAGE_SIZE = 200, :42), so opening a 5,000-message room renders 200 bubbles, not 5,000.
// Historically the unbounded growth came from `loadOlder`: each click prepended another 200 with no ceiling, so
// scrolling to the top of a long room accumulated the whole history in the DOM. #675 added a mount ceiling -
// src/transcriptWindow.ts keeps TRANSCRIPT_MOUNTED_PAGE_LIMIT pages (400 bubbles) in the DOM and releases what the
// user pages past - so the numbers below measure that ceiling instead of a slope.

const ROOM_ID = 'perf-room-1'
const BOT_ID = 'perf-bot-1'
const TOTAL_MESSAGES = 5_000
/** Pages pulled by the "load older" measurement. Full 25-page scroll is not run: the window never mounts it all. */
const OLDER_PAGES_TO_MEASURE = 5
/** Mirrors TRANSCRIPT_MOUNTED_PAGE_LIMIT in src/transcriptWindow.ts - the mounted window, in pages. */
const MOUNTED_PAGE_LIMIT = 2
/** A rough sentence-length payload, so a bubble's node count resembles a real chat turn. */
function messageBody(index: number): string {
  return `Release message ${index}. Review the checklist and deployment plan, then confirm the rollback path. \`fn_${index}()\``
}

const MESSAGES = Array.from({ length: TOTAL_MESSAGES }, (_, index) => ({
  id: `message-${index}`,
  chatRoomId: ROOM_ID,
  role: index % 2 ? 'assistant' : 'user',
  botDefinitionId: index % 2 ? BOT_ID : null,
  senderName: index % 2 ? 'Researcher' : 'User',
  content: messageBody(index),
  // Oldest first, and strictly increasing: createdAt is the cursor `loadOlder` pages by.
  createdAt: new Date(Date.UTC(2026, 0, 1, 0, 0, 0) + index * 60_000).toISOString(),
}))

// Mirrors the payload shape the app parses in e2e/ui.spec.ts's seed (bot fields are read by the sidebar and settings
// tabs; a missing one throws during mount and leaves the page blank).
const bot = {
  id: BOT_ID,
  name: 'Researcher',
  roleDescription: 'Research and evidence',
  systemPrompt: 'Research carefully.',
  isEnabled: true,
  avatarIcon: 'Search',
  avatarColor: '#6366f1',
  llmEndpointId: null,
  hasApiKeyOverride: false,
  approvalPolicy: 'CriticalOnly',
  pluginBindingsJson: '[]',
  mcpServerIdsJson: '[]',
  createdAt: '2026-01-01T00:00:00Z',
}

const room = {
  id: ROOM_ID,
  name: '#perf',
  maxConsecutiveTurns: 6,
  turboModeEnabled: false,
  bots: [bot],
  pluginBindingsJson: '[]',
  createdAt: '2026-01-01T00:00:00Z',
}

async function seedPagingApi(page: Page) {
  await page.route('**/api/**', (route) => {
    const url = new URL(route.request().url())
    const path = url.pathname
    // The glob also matches Vite's own source modules (/src/api/client.ts); only real API calls are mocked.
    if (!path.startsWith('/api/')) return route.continue()
    let data: unknown = []
    if (path === '/api/rooms') {
      data = [room]
    } else if (path === '/api/bots') {
      data = [bot]
    } else if (path === `/api/rooms/${ROOM_ID}/messages`) {
      // Honour the real contract (client.ts:240-249 sends ?limit=&before=) instead of a fixed page size: a client that
      // stopped paging would ask without a limit and get the whole history back, which is the regression to detect.
      const before = url.searchParams.get('before')
      const limit = Number(url.searchParams.get('limit') ?? TOTAL_MESSAGES)
      const eligible = before ? MESSAGES.filter((m) => m.createdAt < before) : MESSAGES
      data = eligible.slice(Math.max(0, eligible.length - limit))
    } else if (path.endsWith('/approvals')) {
      data = []
    } else if (path.endsWith('/status')) {
      data = { isRunning: false }
    } else if (path.endsWith('/automation')) {
      data = { heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0 }
    } else if (path === '/api/app-settings') {
      data = { keepAwakeEnabled: false, automationEnabled: false }
    } else if (path === '/api/endpoints') {
      data = []
    }
    return route.fulfill({ json: data })
  })
  return () => page.unrouteAll({ behavior: 'wait' })
}

/**
 * Bubbles mounted in the transcript. Each stored message renders exactly one "Copy message" button
 * (ChatMessage.tsx:153-156) and nothing else in the page does, so it is a real per-message marker.
 */
const bubbleCount = (page: Page) => page.getByRole('button', { name: 'Copy message' }).count()

async function nodeCount(page: Page) {
  return page.evaluate(() => document.getElementsByTagName('*').length)
}

// Bound per bubble, with margin: 200 bubbles measured ~7k nodes, so ~35 per message; 4x is a regression tripwire,
// not a target. Loosening this is fine; tightening it needs a re-measurement in docs/performance.md.
const NODES_PER_BUBBLE_BOUND = 35 * 4

test.describe('long-chat transcript baseline (#607)', () => {
  test('opening a 5,000-message room renders one page, not the whole history', async ({ page }) => {
    test.slow()
    const teardown = await seedPagingApi(page)
    const startedAt = Date.now()
    await page.goto('/')
    await expect(page.getByRole('heading', { name: '#perf' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Copy message' }).first()).toBeVisible()
    const interactiveMs = Date.now() - startedAt

    const bubbles = await bubbleCount(page)
    const nodes = await nodeCount(page)
    console.log(
      `[perf] open a ${TOTAL_MESSAGES}-message room: ${interactiveMs} ms to first paint of the transcript, ` +
        `${bubbles} bubbles mounted, ${nodes} DOM nodes`,
    )

    // Current behaviour is bounded by the 200-message page cap. Regress to loading everything and this fails loudly.
    expect(bubbles, 'the initial render must stay capped to one history page').toBeLessThanOrEqual(200)
    expect(nodes, 'DOM nodes for one page of transcript').toBeLessThan(200 * NODES_PER_BUBBLE_BOUND)

    await teardown()
  })

  test('"load older" pages stay inside the mount ceiling (#675)', async ({ page }) => {
    test.slow()
    const teardown = await seedPagingApi(page)
    await page.goto('/')
    await expect(page.getByRole('heading', { name: '#perf' })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Load older messages' })).toBeVisible()

    let bubbles = await bubbleCount(page)
    const nodesAfterOpen = await nodeCount(page)
    const samples: { pages: number; bubbles: number; nodes: number }[] = [
      { pages: 1, bubbles, nodes: nodesAfterOpen },
    ]
    const loadOlder = page.getByRole('button', { name: 'Load older messages' })
    for (let next = 2; next <= OLDER_PAGES_TO_MEASURE + 1; next++) {
      await loadOlder.click()
      // The window holds TRANSCRIPT_MOUNTED_PAGE_LIMIT pages, so growth stops at the ceiling no matter how many
      // pages were fetched. A client that mounted everything it loads breaks here, not in the node bound.
      const expected = Math.min(next * 200, 200 * MOUNTED_PAGE_LIMIT, TOTAL_MESSAGES)
      await expect.poll(() => bubbleCount(page), { timeout: 15_000 }).toBe(expected)
      bubbles = expected
      samples.push({ pages: next, bubbles, nodes: await nodeCount(page) })
    }

    for (const s of samples) {
      console.log(`[perf] ${s.pages} page(s) loaded: ${s.bubbles} bubbles, ${s.nodes} DOM nodes`)
    }
    // Paging is now flat, so the useful number is the cost of one mounted bubble at the ceiling.
    const nodesPerBubble = samples.at(-1)!.nodes / samples.at(-1)!.bubbles
    console.log(
      `[perf] ceiling holds: ${samples.at(-1)!.bubbles} bubbles after ${samples.at(-1)!.pages} pages loaded; ` +
        `${nodesPerBubble.toFixed(0)} DOM nodes per bubble at the ceiling; a fully scrolled ` +
        `${TOTAL_MESSAGES}-message room stays at ~${Math.round(200 * MOUNTED_PAGE_LIMIT * nodesPerBubble)} nodes`,
    )

    expect(samples.at(-1)!.bubbles, 'mounted bubbles never exceed the window').toBe(200 * MOUNTED_PAGE_LIMIT)
    expect(samples.at(-1)!.nodes, 'mounted nodes stay at the ceiling budget').toBeLessThan(
      200 * MOUNTED_PAGE_LIMIT * NODES_PER_BUBBLE_BOUND,
    )
    // Paging past the newest page has to leave a way back, or the newest messages become unreachable.
    await expect(page.getByRole('button', { name: 'Jump to newest messages' })).toBeVisible()
    await loadOlder.click()
    await expect.poll(() => bubbleCount(page)).toBe(200 * MOUNTED_PAGE_LIMIT)

    await teardown()
  })
})
