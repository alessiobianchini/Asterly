import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Locator, type Page } from '@playwright/test'

declare global {
  interface Window {
    pushChunk: (event: unknown) => void
    closeStream: () => void
  }
}

const bot = {
  id: 'bot-1', name: 'Researcher', roleDescription: 'Research and evidence',
  systemPrompt: 'Research carefully.', isEnabled: true, avatarIcon: 'Search', avatarColor: '#6366f1',
  llmEndpointId: null, hasApiKeyOverride: false, approvalPolicy: 'CriticalOnly',
  pluginBindingsJson: '[]', mcpServerIdsJson: '[]', createdAt: '2026-01-01T10:00:00Z',
}
const room = {
  id: 'room-1', name: '#release', maxConsecutiveTurns: 6, turboModeEnabled: false,
  bots: [bot], pluginBindingsJson: '[]', createdAt: '2026-01-01T10:00:00Z',
}
const approval = {
  id: 'approval-1', chatRoomId: room.id, botDefinitionId: bot.id, botName: bot.name,
  title: 'Deploy release', rationale: 'Deploy after reviewing the release checklist.',
  impact: 'Service restart', status: 'Pending', createdAt: '2026-01-01T10:01:00Z',
}
// #974: the General tab reads these two endpoints. Without a mapping they fall through to `[]`, and
// `SettingsGeneralTab.tsx:76-77` stores the array before `.join` throws, so the tab dereferences
// `allowedRoomIds` during render instead of showing its form. This fixture is what makes the audit read pixels.
const chatBridge = {
  enabled: true, writeEnabled: false, tokenConfigured: true, secretUnreadable: false,
  boundRoomId: null, allowedChatIds: [123456789], allowedRoomIds: [], pairingCodeActive: false,
}
const appSettings = { keepAwakeEnabled: false, automationEnabled: true, lockedKeys: [], approvalEffectiveMinimumPolicy: null }

async function seed(page: Page, approvalStatus = 'Pending') {
  await page.route('**/api/**', async (route) => {
    const path = new URL(route.request().url()).pathname
    if (!path.startsWith('/api/')) return route.continue()
    let data: unknown = []
    if (path === '/api/rooms') data = [room]
    if (path === '/api/bots') data = [bot]
    if (path === '/api/endpoints') data = [{
      id: 'endpoint-1', name: 'Local endpoint', provider: 'OpenAiCompatible',
      baseUrl: 'http://localhost:1234/v1', modelId: 'test-model', hasApiKey: false,
      isDefault: true, createdAt: bot.createdAt,
    }]
    if (path === '/api/plugins') data = [{
      id: 'plugin-1', name: 'Filesystem', kind: 'Native', endpointOrCommand: 'filesystem',
      isEnabled: true, configJson: '{}', createdAt: bot.createdAt,
    }]
    // #974: without these two mappings the General tab never renders its form, so the audit below measures nothing.
    if (path === '/api/chat-bridge/telegram') data = chatBridge
    if (path === '/api/app-settings') data = appSettings
    if (path === '/api/observability/metrics') data = {
      startedAt: '2026-01-01T08:00:00Z',
      metrics: [{ name: 'asterly.tool.calls', kind: 'counter', total: 89, sum: null, parts: [{ label: 'status=ok', value: 87 }, { label: 'status=failed', value: 2 }] }],
    }
    if (path === '/api/observability/traces') data = [
      { startedAt: '2026-01-01T10:00:00Z', method: 'GET', path: `/api/rooms/${'long-segment'.repeat(8)}`, statusCode: 500, durationMs: 245, traceId: 'trace-1' },
    ]
    if (path === '/api/observability/logs') data = {
      available: true,
      entries: [{ timestamp: '2026-01-01T10:00:00Z', level: 'Error', category: 'Asterly.Plugins', message: `Plugin crashed ${'long-message '.repeat(20)}` }],
    }
    if (path.endsWith('/status')) data = { isRunning: false }
    if (path.endsWith('/approvals')) data = [{ ...approval, status: approvalStatus }]
    if (path.endsWith('/messages')) data = Array.from({ length: 16 }, (_, index) => ({
      id: `message-${index}`, chatRoomId: room.id, role: index % 2 ? 'assistant' : 'user',
      botDefinitionId: index % 2 ? bot.id : null, senderName: index % 2 ? bot.name : 'User',
      content: index === 15 ? `A long link: https://example.com/${'long-path'.repeat(30)}\n\`\`\`ts\nconst result = '${'long-code'.repeat(30)}'\n\`\`\`` : `Release message ${index}. ${'Review the checklist and deployment plan. '.repeat(5)}`,
      createdAt: `2026-01-01T10:00:${String(index).padStart(2, '0')}Z`,
    }))
    await route.fulfill({ json: data })
  })
}

// The app fades colors with a short global transition. Axe reads computed colors, so a scan that lands mid-fade sees a
// blend of the old and new color and reports a false contrast failure (#341). Freeze transitions before scanning.
async function runAxe(page: Page) {
  await page.addStyleTag({ content: '*, *::before, *::after { transition: none !important; animation: none !important; }' })
  return new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21aa']).analyze()
}

async function assertAccessible(page: Page) {
  const result = await runAxe(page)
  expect(result.violations.map(({ id, nodes }) => ({ id, nodes: nodes.map(({ target, failureSummary }) => ({ target, failureSummary })) }))).toEqual([])
}

async function assertContained(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
}

// Moving the reading position by assigning scrollTop is only deterministic if the viewport is already scrollable by
// that much and the app's own follow-scroll has already committed; otherwise the assignment fires no scroll event and
// the pause state is never reached (#639). Wait for the geometry, then dispatch the event explicitly.
async function pauseReadingPosition(viewport: Locator, offsetFromBottom: number) {
  await expect.poll(() => viewport.evaluate((el) => el.scrollHeight - el.clientHeight)).toBeGreaterThan(offsetFromBottom)
  await viewport.evaluate((el, offset) => {
    el.scrollTop = el.scrollHeight - el.clientHeight - offset
    el.dispatchEvent(new Event('scroll'))
  }, offsetFromBottom)
}

async function assertSolidContrast(locator: Locator) {
  const ratio = await locator.evaluate((element) => {
    const context = document.createElement('canvas').getContext('2d')
    if (!context) throw new Error('Canvas color conversion unavailable')
    const luminance = (color: string) => {
      context.fillStyle = color
      context.fillRect(0, 0, 1, 1)
      const channels = [...context.getImageData(0, 0, 1, 1).data].slice(0, 3).map((channel) => {
        const value = channel / 255
        return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4
      })
      return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722
    }
    const style = getComputedStyle(element)
    const foreground = luminance(style.color)
    const background = luminance(style.backgroundColor)
    return (Math.max(foreground, background) + 0.05) / (Math.min(foreground, background) + 0.05)
  })
  expect(ratio, 'Solid status badge text must meet WCAG AA').toBeGreaterThanOrEqual(4.5)
}

// #974: #965 shipped white-on-white because nothing in CI ever opened the General tab. Axe cannot help on its own
// here: most of these elements carry no background of their own, the card paints a token that `index.css` re-maps
// only inside `prefers-color-scheme: dark`, and a mocked jsdom test reads class strings, never pixels. This resolves
// the effective background by walking up to the first ancestor that actually paints one, so a token that stops
// being re-mapped in dark mode fails the run instead of shipping.
async function assertReadableContrast(locator: Locator, label: string) {
  const ratio = await locator.evaluate((element) => {
    const context = document.createElement('canvas').getContext('2d')
    if (!context) throw new Error('Canvas color conversion unavailable')
    const paint = (color: string) => {
      context.clearRect(0, 0, 1, 1)
      context.fillStyle = color
      context.fillRect(0, 0, 1, 1)
      return [...context.getImageData(0, 0, 1, 1).data] as number[]
    }
    const luminance = (channels: number[]) =>
      channels.slice(0, 3)
        .map((channel) => {
          const value = channel / 255
          return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4
        })
        .reduce((sum, channel, index) => sum + channel * [0.2126, 0.7152, 0.0722][index], 0)
    const foreground = getComputedStyle(element).color
    let background: number[] | null = null
    for (let node: Element | null = element; node && !background; node = node.parentElement) {
      const painted = paint(getComputedStyle(node).backgroundColor)
      if (painted[3] > 0) background = painted
    }
    if (!background) throw new Error('No painted background found for the contrast measurement')
    const light = luminance(paint(foreground))
    const dark = luminance(background)
    return (Math.max(light, dark) + 0.05) / (Math.min(light, dark) + 0.05)
  })
  expect(ratio, `${label} must meet WCAG AA contrast`).toBeGreaterThanOrEqual(4.5)
}

for (const colorScheme of ['light', 'dark'] as const) {
  test(`${colorScheme} approval status badges have readable contrast`, async ({ page }) => {
    await page.emulateMedia({ colorScheme })
    for (const status of ['Pending', 'Approved', 'Rejected']) {
      await seed(page, status)
      await page.goto('/')
      await expect(page.getByText(status, { exact: true })).toBeVisible()
      await assertSolidContrast(page.getByText(status, { exact: true }))
      await page.unrouteAll({ behavior: 'wait' })
    }
  })

  for (const width of [320, 375, 768, 1024, 1440]) {
    test(`${colorScheme} ${width}px chat and settings audit`, async ({ page }) => {
      await page.emulateMedia({ colorScheme })
      await page.setViewportSize({ width, height: 900 })
      await seed(page)
      await page.goto('/')
      await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()
      // Below 640 px the secondary actions live behind a More button (issue 410).
      if (width < 640) await page.getByRole('button', { name: 'More', exact: true }).click()
      await expect(page.getByRole('button', { name: 'Export', exact: true })).toBeEnabled()
      await expect(page.getByRole('button', { name: 'Export', exact: true })).toHaveCSS('opacity', '1')
      await assertContained(page)
      await assertAccessible(page)
      if (width !== 320) await expect(page).toHaveScreenshot(`chat-${colorScheme}-${width}.png`, { fullPage: true })
      if (width < 640) {
        await page.getByRole('button', { name: 'Show chats' }).click()
        await assertContained(page)
        await assertAccessible(page)
        await page.getByRole('navigation', { name: 'Chat rooms', exact: true }).getByRole('button', { name: /^#release/ }).click()
        await expect(page.getByRole('button', { name: 'Show chats' })).toHaveAttribute('aria-expanded', 'false')
      } else {
        await page.getByRole('navigation', { name: 'Chat rooms', exact: true }).getByRole('button', { name: /^#release/ }).hover()
        await assertAccessible(page)
      }
      await page.getByRole('button', { name: 'Clear', exact: true }).hover()
      await assertAccessible(page)
      await page.goto('/settings')
      await expect(page.getByRole('heading', { name: 'Bots', exact: true })).toBeVisible()
      for (const [tab, add] of [['Bots', 'New Bot'], ['Rooms', 'New Room'], ['LLM Endpoints', 'New Endpoint'], ['Plugins & MCP', 'Add Plugin']] as const) {
        await page.getByRole('tab', { name: tab, exact: true }).click()
        await assertContained(page)
        await assertAccessible(page)
        if (width !== 320) await expect(page).toHaveScreenshot(`${tab.replaceAll(/[^a-z]/gi, '')}-${colorScheme}-${width}.png`, { fullPage: true })
        const trigger = page.getByRole('button', { name: add, exact: true })
        await trigger.click()
        const dialog = page.getByRole('dialog')
        await expect(dialog).toBeVisible()
        await assertContained(page)
        await assertAccessible(page)
        if (width !== 320) await expect(page).toHaveScreenshot(`${tab.replaceAll(/[^a-z]/gi, '')}-editor-${colorScheme}-${width}.png`, { fullPage: true })
        // The editor is now modal: leaving it open makes the next tab click hit the overlay.
        await page.keyboard.press('Escape')
        await expect(dialog).toBeHidden()
        await expect(trigger).toBeFocused()
      }
      await page.getByRole('tab', { name: 'Observability', exact: true }).click()
      await expect(page.getByRole('log', { name: 'Log entries' })).toBeVisible()
      await assertContained(page)
      await assertAccessible(page)
    })
  }
}

// #974: the matrix above never opens General, which is why #965's white-on-white card shipped green. General has no
// add button, so it cannot join that loop; it gets its own test, and the contrast is measured on the pixels the dark
// palette actually paints rather than on class names.
for (const colorScheme of ['light', 'dark'] as const) {
  test(`${colorScheme} General Telegram bridge card keeps readable contrast in every state`, async ({ page }) => {
    await page.emulateMedia({ colorScheme })
    await page.setViewportSize({ width: 1440, height: 900 })

    // Loading state: hold the bridge read open so the pending line is the only thing the card can say.
    await seed(page)
    let releaseBridge: () => void = () => {}
    const bridgeHeld = new Promise<void>((resolve) => { releaseBridge = resolve })
    await page.route('**/api/chat-bridge/telegram', async (route) => {
      await bridgeHeld
      return route.fulfill({ json: chatBridge })
    })
    await page.goto('/settings')
    await page.getByRole('tab', { name: 'General', exact: true }).click()
    const loading = page.getByText('Loading Telegram bridge settings…', { exact: true })
    await expect(loading).toBeVisible()
    await assertAccessible(page)
    await assertReadableContrast(loading, 'Telegram bridge loading line')
    await releaseBridge()

    // Loaded state: the form, its hints and both action buttons. No toHaveScreenshot here on purpose: a new PNG
    // baseline needs a local `--update-snapshots` run, which issue 809 blocks, and a missing snapshot fails the job.
    await expect(page.getByRole('heading', { name: 'Telegram bridge', exact: true })).toBeVisible()
    await expect(page.getByRole('textbox', { name: 'Allowed chat IDs' })).toHaveValue('123456789')
    await assertContained(page)
    await assertAccessible(page)
    const card = page.locator('section').filter({ has: page.getByRole('heading', { name: 'Telegram bridge', exact: true }) })
    await assertReadableContrast(card.getByRole('heading', { name: 'Telegram bridge', exact: true }), 'card heading')
    await assertReadableContrast(card.getByText(/Outbound-only polling/), 'card subtitle')
    await assertReadableContrast(card.locator('p.bg-amber-50'), 'Turbo Mode caution on its amber surface')
    await assertReadableContrast(card.getByText(/Separate IDs with commas/), 'chat IDs hint')
    await assertReadableContrast(card.getByRole('textbox', { name: 'Bot token' }), 'bot token input text')
    await assertReadableContrast(card.getByRole('textbox', { name: 'Allowed chat IDs' }), 'allowed chat IDs input text')
    await assertReadableContrast(card.getByRole('combobox', { name: 'Bound room' }), 'bound room select text')
    await assertReadableContrast(card.getByRole('button', { name: 'Create pairing code', exact: true }), 'secondary button label')
    await assertReadableContrast(page.getByRole('button', { name: 'Save bridge', exact: true }), 'Save bridge label on indigo')

    // The pairing notice is the one line that only exists after an action, and it sits on the amber surface #965 fixed.
    await page.route('**/api/chat-bridge/telegram/pairing-code', (route) =>
      route.fulfill({ json: { code: 'ABCD1234', expiresAt: '2026-01-01T10:05:00Z' } }))
    await page.getByRole('button', { name: 'Create pairing code', exact: true }).click()
    await expect(card.getByText(/Pairing code/)).toBeVisible()
    await assertAccessible(page)
    await assertReadableContrast(card.locator('p.bg-amber-50').last(), 'pairing notice on its amber surface')

    // Error state: the bridge read failing must still be readable, and its Retry control must not vanish.
    await seed(page)
    await page.route('**/api/chat-bridge/telegram', (route) => route.fulfill({ status: 500, json: { error: 'Telegram bridge settings unavailable' } }))
    await page.goto('/settings')
    await page.getByRole('tab', { name: 'General', exact: true }).click()
    const alert = page.getByRole('alert')
    await expect(alert).toHaveText('Telegram bridge settings unavailable')
    await assertContained(page)
    await assertAccessible(page)
    await assertReadableContrast(alert, 'Telegram bridge load failure alert')
    await assertReadableContrast(page.getByRole('button', { name: 'Retry', exact: true }).first(), 'load failure Retry button')
  })
}

test('at 320x256 (400% zoom) the header takes two rows, the conversation is not squeezed to nothing and is keyboard scrollable', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 256 })
  await seed(page)
  await page.goto('/')
  await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()
  const header = await page.locator('header').last().boundingBox()
  const conversation = await page.locator('#conversation').boundingBox()
  expect(header!.height).toBeLessThanOrEqual(80)
  // Was 32 px (12%) under a 206 px header; issue 410 asks for at least half of the viewport.
  expect(conversation!.height / 256).toBeGreaterThanOrEqual(0.5)
  await expect(page.locator('#conversation')).toHaveAttribute('tabindex', '0')
  await assertAccessible(page)
})

test('keyboard focus, scroll pause/resume, and reduced motion', async ({ page }) => {
  await seed(page)
  await page.goto('/')
  const viewport = page.getByRole('main', { name: 'Conversation' })
  await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()
  await expect.poll(() => viewport.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)).toBeLessThanOrEqual(1)
  await pauseReadingPosition(viewport, 200)
  const jump = page.getByRole('button', { name: 'Scroll to bottom' })
  await expect(jump).toBeVisible()
  await jump.click()
  await expect(jump).toBeHidden()
  await expect.poll(() => viewport.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)).toBeLessThanOrEqual(1)
  await page.getByRole('link', { name: 'Settings', exact: true }).focus()
  await page.keyboard.press('Tab')
  const outline = await page.evaluate(() => getComputedStyle(document.activeElement!).outlineStyle)
  expect(outline).toBe('solid')
  // Issue 763: the composer and the message filter must keep a visible focus ring (WCAG 2.4.7).
  const composer = page.getByRole('textbox', { name: 'Message', exact: true })
  const filter = page.getByRole('searchbox', { name: 'Filter messages' })
  for (const [label, control] of [['Message', composer], ['Filter messages', filter]] as const) {
    await control.scrollIntoViewIfNeeded()
    await control.focus()
    const [style, width] = await control.evaluate((el) => {
      const computed = getComputedStyle(el)
      return [computed.outlineStyle, parseFloat(computed.outlineWidth)] as const
    })
    expect(style, label).toBe('solid')
    expect(width, label).toBeGreaterThanOrEqual(2)
  }
  const approvalComment = page.getByRole('textbox', { name: 'Comment on Deploy release' })
  await approvalComment.scrollIntoViewIfNeeded()
  await approvalComment.focus()
  await expect.poll(() => approvalComment.evaluate((el) => getComputedStyle(el).outlineStyle)).toBe('solid')
  await page.getByRole('textbox', { name: 'Message', exact: true }).fill('@Res')
  await expect(page.getByRole('option', { name: /Researcher/ })).toHaveAttribute('aria-selected', 'true')
  await assertAccessible(page)
  await page.keyboard.press('Enter')
  await expect(page.getByRole('textbox', { name: 'Message', exact: true })).toHaveValue('@Researcher ')
})

for (const colorScheme of ['light', 'dark'] as const) {
  test(`${colorScheme} continuous responsive sweep`, async ({ page }) => {
    await page.emulateMedia({ colorScheme })
    await seed(page)
    const widths = [...new Set([640, 641, 1024, 1025, ...Array.from({ length: 41 }, (_, index) => 320 + index * 32)])]
    for (const section of ['chat', 'Bots', 'Rooms', 'LLM Endpoints', 'Plugins & MCP']) {
      if (section === 'chat') {
        await page.goto('/')
        await expect(page.getByRole('button', { name: 'Export', exact: true })).toBeEnabled()
      } else {
        if (section === 'Bots') await page.goto('/settings')
        await page.getByRole('tab', { name: section, exact: true }).click()
        await expect(page.getByRole('heading', { name: section === 'Rooms' ? 'Chat Rooms' : section, exact: true })).toBeVisible()
      }
      for (const width of widths) {
        await page.setViewportSize({ width, height: 640 })
        await assertContained(page)
        if (section === 'chat') {
          expect(await page.getByRole('button', { name: /chats$/ }).isVisible()).toBe(width <= 640)
        }
      }
    }
  })

  for (const width of [375, 1440]) {
    test(`${colorScheme} ${width}px follows streamed tokens without moving history or page chrome`, async ({ page }) => {
      await page.emulateMedia({ colorScheme })
      await page.setViewportSize({ width, height: 900 })
      await seed(page)
      await page.addInitScript(() => {
        const originalFetch = window.fetch
        window.fetch = (input, init) => {
          if (typeof input === 'string' && input.endsWith('/chat')) {
            return Promise.resolve(new Response(new ReadableStream({
              start(controller) {
                window.pushChunk = (event) => controller.enqueue(new TextEncoder().encode(`data: ${JSON.stringify(event)}\n\n`))
                window.closeStream = () => controller.close()
              },
            }), { headers: { 'Content-Type': 'text/event-stream' } }))
          }
          return originalFetch(input, init)
        }
      })
      await page.goto('/')
      const viewport = page.getByRole('main', { name: 'Conversation' })
      const distanceFromBottom = () => viewport.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)
      const composer = page.getByRole('textbox', { name: 'Message', exact: true })
      if (width < 640) await page.getByRole('button', { name: 'More', exact: true }).click()
      await expect(page.getByRole('button', { name: 'Export', exact: true })).toBeEnabled()
      await composer.fill('Please continue')
      await page.getByRole('button', { name: 'Send', exact: true }).click()
      await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeVisible()
      await page.getByRole('button', { name: 'Stop', exact: true }).focus()
      await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
      await expect.poll(() => page.evaluate(() => typeof window.pushChunk)).toBe('function')
      const push = (event: unknown) => page.evaluate((chunk) => window.pushChunk(chunk), event)
      await push({ type: 'RUN_STARTED', threadId: room.id, runId: 'run-1' })
      await push({ type: 'TEXT_MESSAGE_START', messageId: 'stream-1', role: 'assistant', botId: bot.id, botName: bot.name })
      await expect(viewport.getByText('Thinking...', { exact: true })).toBeVisible()
      await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
      await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'First tokens. '.repeat(200) })
      await expect(viewport.getByText(/First tokens/)).toBeVisible()
      await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
      const headerBefore = await page.getByRole('banner').boundingBox()
      const footerBefore = await page.getByRole('contentinfo').boundingBox()
      await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'More tokens. '.repeat(100) })
      await expect(viewport.getByText(/More tokens/)).toBeVisible()
      await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeFocused()
      await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
      expect(await page.getByRole('banner').boundingBox()).toEqual(headerBefore)
      expect(await page.getByRole('contentinfo').boundingBox()).toEqual(footerBefore)
      const spinner = page.locator('.animate-spin').first()
      expect(await spinner.evaluate((el) => parseFloat(getComputedStyle(el).animationDuration))).toBeLessThan(0.001)
      await assertContained(page)
      await assertAccessible(page)
      await pauseReadingPosition(viewport, 200)
      await expect(page.getByRole('button', { name: 'Scroll to bottom' })).toBeVisible()
      const readingPosition = await viewport.evaluate((el) => el.scrollTop)
      await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'Tokens while paused. '.repeat(100) })
      await expect(viewport.getByText(/Tokens while paused/)).toBeAttached()
      expect(await viewport.evaluate((el) => el.scrollTop)).toBe(readingPosition)
      await pauseReadingPosition(viewport, 40)
      await expect(page.getByRole('button', { name: 'Scroll to bottom' })).toBeHidden()
      await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'Resumed tokens. '.repeat(100) })
      await expect(viewport.getByText(/Resumed tokens/)).toBeVisible()
      await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
      await push({ type: 'TEXT_MESSAGE_END', messageId: 'stream-1' })
      await push({ type: 'RUN_FINISHED', threadId: room.id, runId: 'run-1', reason: 'Completed' })
      await page.evaluate(() => window.closeStream())
      await expect(page.getByRole('button', { name: 'Send', exact: true })).toBeVisible()
      await expect(composer).toBeFocused()
    })
  }

  test(`${colorScheme} sign-in and settings error states`, async ({ page }) => {
    await page.emulateMedia({ colorScheme })
    await page.setViewportSize({ width: 375, height: 900 })
    await seed(page)
    await page.route('**/api/rooms', (route) => route.fulfill({ status: 401, json: { error: 'Session expired' } }))
    // A running local instance would answer with its real keys folder and change the snapshot.
    await page.route('**/auth/info', (route) => route.fulfill({ json: { keysFolder: null } }))
    await page.goto('/')
    await expect(page.getByRole('heading', { name: 'Sign-in required' })).toBeVisible()
    await assertAccessible(page)
    await assertContained(page)
    await expect(page).toHaveScreenshot(`sign-in-${colorScheme}-375.png`, { fullPage: true })
    await page.unroute('**/api/rooms')
    await page.route('**/api/bots', (route) => route.fulfill({ status: 500, json: { error: 'Settings unavailable' } }))
    await page.goto('/settings')
    await expect(page.getByRole('alert')).toHaveText('Settings unavailable')
    await assertAccessible(page)
    await assertContained(page)
    await expect(page).toHaveScreenshot(`settings-error-${colorScheme}-375.png`, { fullPage: true })
  })
}

type TabStop = { name: string; outline: string; visible: boolean }

// Presses Tab through the page (focus wraps through the browser chrome, reported as body) and returns every stop.
async function tabThrough(page: Page, presses = 90): Promise<TabStop[]> {
  const stops: TabStop[] = []
  for (let i = 0; i < presses; i++) {
    await page.keyboard.press('Tab')
    const stop = await page.evaluate(() => {
      const el = document.activeElement as HTMLElement | null
      if (!el || el === document.body) return null
      const labelledBy = el.getAttribute('aria-labelledby')
      const name = (
        el.getAttribute('aria-label') ||
        (labelledBy && document.getElementById(labelledBy)?.textContent) ||
        (el as HTMLInputElement).labels?.[0]?.textContent ||
        el.textContent ||
        el.getAttribute('title') ||
        el.getAttribute('placeholder') ||
        ''
      ).trim()
      const rect = el.getBoundingClientRect()
      return {
        name: name || `UNNAMED ${el.outerHTML.slice(0, 80)}`,
        outline: getComputedStyle(el).outlineStyle,
        visible: rect.width > 0 && rect.height > 0,
      }
    })
    if (stop) stops.push(stop)
  }
  return stops
}

function expectAccessibleTabStops(stops: TabStop[]) {
  expect(stops.length).toBeGreaterThan(3)
  expect(stops.filter((s) => s.name.startsWith('UNNAMED'))).toEqual([])
  expect(stops.filter((s) => s.outline === 'none')).toEqual([])
  expect(stops.filter((s) => !s.visible)).toEqual([])
}

for (const route of ['/', '/settings'] as const) {
  test(`keyboard tour of ${route}: every tab stop is named and shows a focus ring`, async ({ page }) => {
    await seed(page)
    await page.goto(route)
    await expect(page.getByRole('heading', { name: route === '/' ? '#release' : 'Settings' }).first()).toBeVisible()
    expectAccessibleTabStops(await tabThrough(page))
  })
}

test('keyboard tour of the chat while a run is active reaches the Stop control', async ({ page }) => {
  await seed(page)
  await page.route('**/api/rooms/*/status', (route) => route.fulfill({ json: { isRunning: true, activeTurn: null } }))
  await page.goto('/')
  await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()
  const stops = await tabThrough(page)
  expectAccessibleTabStops(stops)
  expect(stops.map((x) => x.name)).toContain('Stop')
})

test('keyboard tour of the bot editor: every field and action is named and focusable', async ({ page }) => {
  await seed(page)
  await page.goto('/settings')
  await page.getByRole('button', { name: 'New Bot' }).click()
  await expect(page.getByRole('textbox', { name: /name/i }).first()).toBeVisible()
  const stops = await tabThrough(page, 120)
  expectAccessibleTabStops(stops)
  expect(stops.length).toBeGreaterThan(15)
})

// #310: the /wiki route only reached the audit at one width and one theme, so a regression in the
// desktop layout or in the dark palette stayed green.
for (const colorScheme of ['light', 'dark'] as const) {
  for (const width of [375, 1440]) {
    test(`${colorScheme} ${width}px wiki keeps a readable content column, reaches the page list and passes axe`, async ({ page }) => {
      await page.emulateMedia({ colorScheme })
      await seed(page)
      await page.route('**/api/wiki', (route) => route.fulfill({ json: { pages: [], recent: [] } }))
      await page.setViewportSize({ width, height: 900 })
      await page.goto('/wiki')
      await expect(page.getByRole('heading', { name: 'Workspace wiki', exact: true })).toBeVisible()
      const box = await page.locator('main').boundingBox()
      expect(box?.width ?? 0).toBeGreaterThanOrEqual(300)
      await assertContained(page)
      const toggle = page.getByRole('button', { name: 'Toggle wiki pages' })
      if (width < 768) {
        await expect(toggle).toHaveAttribute('aria-expanded', 'false')
        await toggle.click()
        await expect(toggle).toHaveAttribute('aria-expanded', 'true')
      } else {
        // At md and above the sidebar is static, so the collapse control must not steal focus.
        await expect(toggle).toBeHidden()
      }
      await expect(page.getByPlaceholder('Search wiki...')).toBeVisible()
      const result = await runAxe(page)
      expect(result.violations.map((v) => `${v.id}: ${v.nodes.length}`)).toEqual([])
    })
  }
}

// #756: the shortcuts list joins the shared dialog layer stack (#754/#755), which up to now was only
// proven under jsdom. A layer that stops pushing itself onto the stack keeps Escape, the Tab trap and
// the ref-counted scroll lock to the panel underneath - invisible to CI unless the browser asserts it.
test('the shortcuts dialog behaves as a modal layer in a real browser', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 })
  await seed(page)
  await page.goto('/')
  await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()

  const trigger = page.getByRole('button', { name: 'Keyboard shortcuts', exact: true })
  const dialog = page.getByRole('dialog', { name: 'Keyboard shortcuts', exact: true })
  const close = dialog.getByRole('button', { name: 'Close', exact: true })

  await trigger.click()
  await expect(dialog).toBeVisible()
  await expect(close).toBeFocused()
  // The stack owns the page scroll while the top layer is open, and hands it back when it pops.
  await expect.poll(() => page.evaluate(() => document.body.style.overflow)).toBe('hidden')
  await assertContained(page)
  await assertAccessible(page)

  // The panel has exactly one control, so Tab must stay on it instead of falling through to the composer.
  for (let press = 0; press < 3; press++) {
    await page.keyboard.press('Tab')
    await expect(close).toBeFocused()
  }
  await expect(page.getByRole('textbox', { name: 'Message', exact: true })).not.toBeFocused()

  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect(trigger).toBeFocused()
  await expect.poll(() => page.evaluate(() => document.body.style.overflow)).toBe('')

  // The "?" accelerator opens the same layer, so it owes the user the same modal behaviour.
  await page.getByRole('main', { name: 'Conversation', exact: true }).focus()
  await page.keyboard.press('?')
  await expect(dialog).toBeVisible()
  await expect(close).toBeFocused()
  await assertAccessible(page)
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect.poll(() => page.evaluate(() => document.body.style.overflow)).toBe('')
})

// #758: the test above opens the shortcuts dialog as the only layer, so isTopDialogLayer() is never
// compared against a non-empty stack - the exact property #754 restored. A confirmation is reachable
// underneath it: ChatPage.tsx excludes only inputs from the "?" trigger, so "?" pressed while focus is
// on the confirmation's Cancel button opens the shortcuts list on top of it.
test('one Escape closes only the top layer when the shortcuts dialog opens over a confirmation', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 })
  await seed(page)
  await page.goto('/')
  await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()

  await page.getByRole('button', { name: /^Turbo (ON|OFF)$/ }).click()
  const confirm = page.getByRole('alertdialog')
  await expect(confirm).toBeVisible()
  const cancel = confirm.getByRole('button', { name: 'Cancel', exact: true })
  // Focus starts on Cancel so Enter can never run the destructive action.
  await expect(cancel).toBeFocused()

  await page.keyboard.press('?')
  const dialog = page.getByRole('dialog', { name: 'Keyboard shortcuts', exact: true })
  await expect(dialog).toBeVisible()
  await expect(confirm).toBeVisible()
  await expect(dialog.getByRole('button', { name: 'Close', exact: true })).toBeFocused()
  await assertContained(page)

  // The list owns the keyboard now, so a single Escape must leave the confirmation standing.
  await page.keyboard.press('Escape')
  await expect(dialog).toBeHidden()
  await expect(confirm).toBeVisible()
  await expect(cancel).toBeFocused()
  // The layer underneath still holds the ref-counted scroll lock.
  await expect.poll(() => page.evaluate(() => document.body.style.overflow)).toBe('hidden')

  await page.keyboard.press('Escape')
  await expect(confirm).toBeHidden()
  await expect.poll(() => page.evaluate(() => document.body.style.overflow)).toBe('')
})

for (const colorScheme of ['light', 'dark'] as const) {
  for (const width of [375, 1024]) {
    test(`${colorScheme} ${width}px first-run guide and About card stay contained and pass axe`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 })
      await page.emulateMedia({ colorScheme })
      await seed(page)
      // Later routes win: an empty room whose only endpoint is the untouched seeded placeholder is a fresh install.
      await page.route('**/api/rooms/*/messages*', (route) => route.fulfill({ json: [] }))
      await page.route('**/api/rooms/*/approvals*', (route) => route.fulfill({ json: [] }))
      await page.route('**/api/endpoints', (route) => route.fulfill({ json: [{
        id: 'endpoint-1', name: 'freellmapi', provider: 'OpenAiCompatible', baseUrl: 'http://localhost:8000/v1',
        modelId: 'auto', hasApiKey: false, isDefault: true, createdAt: bot.createdAt,
      }] }))
      await page.route('**/api/system/about', (route) => route.fulfill({ json: {
        name: 'Asterly', version: '1.2.3', commit: '0123456789abcdef', license: 'MIT',
      } }))

      await page.goto('/')
      await expect(page.getByRole('heading', { name: 'Set up Asterly' })).toBeVisible()
      await assertContained(page)
      await assertAccessible(page)

      await page.goto('/settings?tab=diagnostics')
      await expect(page.getByRole('heading', { name: 'About Asterly' })).toBeVisible()
      await expect(page.getByText('0123456', { exact: true })).toBeVisible()
      await assertContained(page)
      await assertAccessible(page)
    })
  }
}
