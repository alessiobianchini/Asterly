# Instructions

- Following Playwright test failed.
- Explain why, be concise, respect Playwright best practices.
- Provide a snippet of code with the fix, if possible.

# Test info

- Name: src\mafbot-web\e2e\ui.spec.ts >> light continuous responsive sweep
- Location: src\mafbot-web\e2e\ui.spec.ts:161:3

# Error details

```
Error: page.goto: Protocol error (Page.navigate): Cannot navigate to invalid URL
Call log:
  - navigating to "/", waiting until "load"

```

# Test source

```ts
  67  |     if (!context) throw new Error('Canvas color conversion unavailable')
  68  |     const luminance = (color: string) => {
  69  |       context.fillStyle = color
  70  |       context.fillRect(0, 0, 1, 1)
  71  |       const channels = [...context.getImageData(0, 0, 1, 1).data].slice(0, 3).map((channel) => {
  72  |         const value = channel / 255
  73  |         return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4
  74  |       })
  75  |       return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722
  76  |     }
  77  |     const style = getComputedStyle(element)
  78  |     const foreground = luminance(style.color)
  79  |     const background = luminance(style.backgroundColor)
  80  |     return (Math.max(foreground, background) + 0.05) / (Math.min(foreground, background) + 0.05)
  81  |   })
  82  |   expect(ratio, 'Solid status badge text must meet WCAG AA').toBeGreaterThanOrEqual(4.5)
  83  | }
  84  | 
  85  | for (const colorScheme of ['light', 'dark'] as const) {
  86  |   test(`${colorScheme} approval status badges have readable contrast`, async ({ page }) => {
  87  |     await page.emulateMedia({ colorScheme })
  88  |     for (const status of ['Pending', 'Approved', 'Rejected']) {
  89  |       await seed(page, status)
  90  |       await page.goto('/')
  91  |       await expect(page.getByText(status, { exact: true })).toBeVisible()
  92  |       await assertSolidContrast(page.getByText(status, { exact: true }))
  93  |       await page.unrouteAll({ behavior: 'wait' })
  94  |     }
  95  |   })
  96  | 
  97  |   for (const width of [320, 375, 768, 1024, 1440]) {
  98  |     test(`${colorScheme} ${width}px chat and settings audit`, async ({ page }) => {
  99  |       await page.emulateMedia({ colorScheme })
  100 |       await page.setViewportSize({ width, height: 900 })
  101 |       await seed(page)
  102 |       await page.goto('/')
  103 |       await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()
  104 |       await expect(page.getByRole('button', { name: 'Export', exact: true })).toBeEnabled()
  105 |       await expect(page.getByRole('button', { name: 'Export', exact: true })).toHaveCSS('opacity', '1')
  106 |       await assertContained(page)
  107 |       await assertAccessible(page)
  108 |       if (width !== 320) await expect(page).toHaveScreenshot(`chat-${colorScheme}-${width}.png`, { fullPage: true })
  109 |       if (width < 640) {
  110 |         await page.getByRole('button', { name: 'Show chats' }).click()
  111 |         await assertContained(page)
  112 |         await assertAccessible(page)
  113 |         await page.getByRole('navigation', { name: 'Chat rooms', exact: true }).getByRole('button', { name: /^#release/ }).click()
  114 |         await expect(page.getByRole('button', { name: 'Show chats' })).toHaveAttribute('aria-expanded', 'false')
  115 |       } else {
  116 |         await page.getByRole('navigation', { name: 'Chat rooms', exact: true }).getByRole('button', { name: /^#release/ }).hover()
  117 |         await assertAccessible(page)
  118 |       }
  119 |       await page.getByRole('button', { name: 'Clear', exact: true }).hover()
  120 |       await assertAccessible(page)
  121 |       await page.goto('/settings')
  122 |       await expect(page.getByRole('heading', { name: 'Bots', exact: true })).toBeVisible()
  123 |       for (const [tab, add] of [['Bots', 'New Bot'], ['Rooms', 'New Room'], ['LLM Endpoints', 'New Endpoint'], ['Plugins & MCP', 'Add Plugin']] as const) {
  124 |         await page.getByRole('tab', { name: tab, exact: true }).click()
  125 |         await assertContained(page)
  126 |         await assertAccessible(page)
  127 |         if (width !== 320) await expect(page).toHaveScreenshot(`${tab.replaceAll(/[^a-z]/gi, '')}-${colorScheme}-${width}.png`, { fullPage: true })
  128 |         await page.getByRole('button', { name: add, exact: true }).click()
  129 |         await assertContained(page)
  130 |         await assertAccessible(page)
  131 |         if (width !== 320) await expect(page).toHaveScreenshot(`${tab.replaceAll(/[^a-z]/gi, '')}-editor-${colorScheme}-${width}.png`, { fullPage: true })
  132 |       }
  133 |     })
  134 |   }
  135 | }
  136 | 
  137 | test('keyboard focus, scroll pause/resume, and reduced motion', async ({ page }) => {
  138 |   await seed(page)
  139 |   await page.goto('/')
  140 |   const viewport = page.getByRole('main', { name: 'Conversation' })
  141 |   await expect(page.getByRole('heading', { name: '#release' })).toBeVisible()
  142 |   await expect.poll(() => viewport.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)).toBeLessThanOrEqual(1)
  143 |   await viewport.evaluate((el) => { el.scrollTop -= 200 })
  144 |   const jump = page.getByRole('button', { name: 'Scroll to bottom' })
  145 |   await expect(jump).toBeVisible()
  146 |   await jump.click()
  147 |   await expect(jump).toBeHidden()
  148 |   await expect.poll(() => viewport.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)).toBeLessThanOrEqual(1)
  149 |   await page.getByRole('link', { name: 'Settings', exact: true }).focus()
  150 |   await page.keyboard.press('Tab')
  151 |   const outline = await page.evaluate(() => getComputedStyle(document.activeElement!).outlineStyle)
  152 |   expect(outline).toBe('solid')
  153 |   await page.getByRole('textbox', { name: 'Message', exact: true }).fill('@Res')
  154 |   await expect(page.getByRole('option', { name: /Researcher/ })).toHaveAttribute('aria-selected', 'true')
  155 |   await assertAccessible(page)
  156 |   await page.keyboard.press('Enter')
  157 |   await expect(page.getByRole('textbox', { name: 'Message', exact: true })).toHaveValue('@Researcher ')
  158 | })
  159 | 
  160 | for (const colorScheme of ['light', 'dark'] as const) {
  161 |   test(`${colorScheme} continuous responsive sweep`, async ({ page }) => {
  162 |     await page.emulateMedia({ colorScheme })
  163 |     await seed(page)
  164 |     const widths = [...new Set([640, 641, 1024, 1025, ...Array.from({ length: 41 }, (_, index) => 320 + index * 32)])]
  165 |     for (const section of ['chat', 'Bots', 'Rooms', 'LLM Endpoints', 'Plugins & MCP']) {
  166 |       if (section === 'chat') {
> 167 |         await page.goto('/')
      |                    ^ Error: page.goto: Protocol error (Page.navigate): Cannot navigate to invalid URL
  168 |         await expect(page.getByRole('button', { name: 'Export', exact: true })).toBeEnabled()
  169 |       } else {
  170 |         if (section === 'Bots') await page.goto('/settings')
  171 |         await page.getByRole('tab', { name: section, exact: true }).click()
  172 |         await expect(page.getByRole('heading', { name: section === 'Rooms' ? 'Chat Rooms' : section, exact: true })).toBeVisible()
  173 |       }
  174 |       for (const width of widths) {
  175 |         await page.setViewportSize({ width, height: 640 })
  176 |         await assertContained(page)
  177 |         if (section === 'chat') {
  178 |           expect(await page.getByRole('button', { name: /chats$/ }).isVisible()).toBe(width <= 640)
  179 |         }
  180 |       }
  181 |     }
  182 |   })
  183 | 
  184 |   for (const width of [375, 1440]) {
  185 |     test(`${colorScheme} ${width}px follows streamed tokens without moving history or page chrome`, async ({ page }) => {
  186 |       await page.emulateMedia({ colorScheme })
  187 |       await page.setViewportSize({ width, height: 900 })
  188 |       await seed(page)
  189 |       await page.addInitScript(() => {
  190 |         const originalFetch = window.fetch
  191 |         window.fetch = (input, init) => {
  192 |           if (typeof input === 'string' && input.endsWith('/chat')) {
  193 |             return Promise.resolve(new Response(new ReadableStream({
  194 |               start(controller) {
  195 |                 window.pushChunk = (event) => controller.enqueue(new TextEncoder().encode(`data: ${JSON.stringify(event)}\n\n`))
  196 |                 window.closeStream = () => controller.close()
  197 |               },
  198 |             }), { headers: { 'Content-Type': 'text/event-stream' } }))
  199 |           }
  200 |           return originalFetch(input, init)
  201 |         }
  202 |       })
  203 |       await page.goto('/')
  204 |       const viewport = page.getByRole('main', { name: 'Conversation' })
  205 |       const distanceFromBottom = () => viewport.evaluate((el) => el.scrollHeight - el.clientHeight - el.scrollTop)
  206 |       const composer = page.getByRole('textbox', { name: 'Message', exact: true })
  207 |       await expect(page.getByRole('button', { name: 'Export', exact: true })).toBeEnabled()
  208 |       await composer.fill('Please continue')
  209 |       await page.getByRole('button', { name: 'Send', exact: true }).click()
  210 |       await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeVisible()
  211 |       await page.getByRole('button', { name: 'Stop', exact: true }).focus()
  212 |       await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
  213 |       await expect.poll(() => page.evaluate(() => typeof window.pushChunk)).toBe('function')
  214 |       const push = (event: unknown) => page.evaluate((chunk) => window.pushChunk(chunk), event)
  215 |       await push({ type: 'RUN_STARTED', threadId: room.id, runId: 'run-1' })
  216 |       await push({ type: 'TEXT_MESSAGE_START', messageId: 'stream-1', role: 'assistant', botId: bot.id, botName: bot.name })
  217 |       await expect(viewport.getByText('Thinking...', { exact: true })).toBeVisible()
  218 |       await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
  219 |       await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'First tokens. '.repeat(200) })
  220 |       await expect(viewport.getByText(/First tokens/)).toBeVisible()
  221 |       await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
  222 |       const headerBefore = await page.getByRole('banner').boundingBox()
  223 |       const footerBefore = await page.getByRole('contentinfo').boundingBox()
  224 |       await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'More tokens. '.repeat(100) })
  225 |       await expect(viewport.getByText(/More tokens/)).toBeVisible()
  226 |       await expect(page.getByRole('button', { name: 'Stop', exact: true })).toBeFocused()
  227 |       await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
  228 |       expect(await page.getByRole('banner').boundingBox()).toEqual(headerBefore)
  229 |       expect(await page.getByRole('contentinfo').boundingBox()).toEqual(footerBefore)
  230 |       const spinner = page.locator('.animate-spin').first()
  231 |       expect(await spinner.evaluate((el) => parseFloat(getComputedStyle(el).animationDuration))).toBeLessThan(0.001)
  232 |       await assertContained(page)
  233 |       await assertAccessible(page)
  234 |       await viewport.evaluate((el) => { el.scrollTop -= 200 })
  235 |       await expect(page.getByRole('button', { name: 'Scroll to bottom' })).toBeVisible()
  236 |       const readingPosition = await viewport.evaluate((el) => el.scrollTop)
  237 |       await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'Tokens while paused. '.repeat(100) })
  238 |       await expect(viewport.getByText(/Tokens while paused/)).toBeAttached()
  239 |       expect(await viewport.evaluate((el) => el.scrollTop)).toBe(readingPosition)
  240 |       await viewport.evaluate((el) => { el.scrollTop = el.scrollHeight - el.clientHeight - 40 })
  241 |       await expect(page.getByRole('button', { name: 'Scroll to bottom' })).toBeHidden()
  242 |       await push({ type: 'TEXT_MESSAGE_CONTENT', messageId: 'stream-1', delta: 'Resumed tokens. '.repeat(100) })
  243 |       await expect(viewport.getByText(/Resumed tokens/)).toBeVisible()
  244 |       await expect.poll(distanceFromBottom).toBeLessThanOrEqual(1)
  245 |       await push({ type: 'TEXT_MESSAGE_END', messageId: 'stream-1' })
  246 |       await push({ type: 'RUN_FINISHED', threadId: room.id, runId: 'run-1', reason: 'Completed' })
  247 |       await page.evaluate(() => window.closeStream())
  248 |       await expect(page.getByRole('button', { name: 'Send', exact: true })).toBeVisible()
  249 |       await expect(composer).toBeFocused()
  250 |     })
  251 |   }
  252 | 
  253 |   test(`${colorScheme} sign-in and settings error states`, async ({ page }) => {
  254 |     await page.emulateMedia({ colorScheme })
  255 |     await page.setViewportSize({ width: 375, height: 900 })
  256 |     await seed(page)
  257 |     await page.route('**/api/rooms', (route) => route.fulfill({ status: 401, json: { error: 'Session expired' } }))
  258 |     await page.goto('/')
  259 |     await expect(page.getByRole('heading', { name: 'Sign-in required' })).toBeVisible()
  260 |     await assertAccessible(page)
  261 |     await assertContained(page)
  262 |     await expect(page).toHaveScreenshot(`sign-in-${colorScheme}-375.png`, { fullPage: true })
  263 |     await page.unroute('**/api/rooms')
  264 |     await page.route('**/api/bots', (route) => route.fulfill({ status: 500, json: { error: 'Settings unavailable' } }))
  265 |     await page.goto('/settings')
  266 |     await expect(page.getByRole('alert')).toHaveText('Settings unavailable')
  267 |     await assertAccessible(page)
```