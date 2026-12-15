import { expect, test, type Page } from '@playwright/test'

// Issue 607: the performance baseline for long chats. This spec measures the *frontend* cost of a room holding
// TOTAL_MESSAGES messages. The API is mocked (no backend, no LLM), so every number here is purely what the transcript
// costs the browser - which is what "the transcript is not virtualised" is about.
//
// Premise this documents (observed in src/asterly-web/src/hooks/useRoomChat.ts): the initial history load is capped at
// one page (MESSAGE_PAGE_SIZE = 200, :39 and :892/:237), so opening a 5,000-message room renders 200 bubbles, not
// 5,000. Unbounded growth comes from `loadOlder` (:919-939): each "Load older messages" click prepends another 200
// (:925, cursor `before: oldest.createdAt`) with no ceiling, and :931 keeps the control visible while pages are full.
// So scrolling to the top of a long room accumulates the whole history in the DOM. Virtualisation is a follow-up
// issue; this PR only records the numbers and keeps a generous regression bound.

const ROOM_ID = 'perf-room-1'
const BOT_ID = 'perf-bot-1'
const TOTAL_MESSAGES = 5_000
/** Pages pulled by the "load older" measurement. Full 25-page scroll is not run: it would mount 5,000 bubbles. */
const OLDER_PAGES_TO_MEASURE = 5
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
  page.on('pageerror', (error) => console.log('[debug] pageerror:', String(error).slice(0, 300)))
  await page.route('**/api/**', (route) => {
    const url = new URL(route.request().url())
    const path = url.pathname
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
    console.log('[debug] rendered:', await page.evaluate(() => document.body.innerText.slice(0, 400)))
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

  test('each "load older" page adds a full page of mounted messages (no ceiling today)', async ({ page }) => {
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
      bubbles = await expect
        .poll(() => bubbleCount(page), { timeout: 15_000 })
        .toBe(Math.min(next * 200, TOTAL_MESSAGES))
      samples.push({ pages: next, bubbles, nodes: await nodeCount(page) })
    }

    for (const s of samples) {
      console.log(`[perf] ${s.pages} page(s) loaded: ${s.bubbles} bubbles, ${s.nodes} DOM nodes`)
    }
    const perNodePerPage = (samples.at(-1)!.nodes - nodesAfterOpen) / (samples.at(-1)!.pages - 1)
    console.log(
      `[perf] growth: ${perNodePerPage.toFixed(0)} DOM nodes per extra page of 200 messages; ` +
        `a fully scrolled ${TOTAL_MESSAGES}-message room projects to ~${Math.round(
          (TOTAL_MESSAGES / 200) * perNodePerPage,
        )} nodes`,
    )

    // Documents the unaccumulated-to-a-ceiling behaviour: growth is linear in pages loaded. A virtualised transcript
    // would change this assertion, which is the point of recording it here.
    expect(samples[1]!.bubbles - samples[0]!.bubbles, 'page 2 prepends a full page').toBe(200)
    expect(perNodePerPage, 'node growth per page stays linear, not quadratic').toBeLessThan(200 * NODES_PER_BUBBLE_BOUND)
    expect(samples.at(-1)!.nodes, 'mounted nodes after 6 pages').toBeLessThan(6 * 200 * NODES_PER_BUBBLE_BOUND)

    await teardown()
  })
})
