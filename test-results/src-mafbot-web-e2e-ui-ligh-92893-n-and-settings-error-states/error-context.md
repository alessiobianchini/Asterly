# Instructions

- Following Playwright test failed.
- Explain why, be concise, respect Playwright best practices.
- Provide a snippet of code with the fix, if possible.

# Test info

- Name: src\mafbot-web\e2e\ui.spec.ts >> light sign-in and settings error states
- Location: src\mafbot-web\e2e\ui.spec.ts:253:3

# Error details

```
Error: page.goto: Protocol error (Page.navigate): Cannot navigate to invalid URL
Call log:
  - navigating to "/", waiting until "load"

```

# Test source

```ts
  158 | })
  159 | 
  160 | for (const colorScheme of ['light', 'dark'] as const) {
  161 |   test(`${colorScheme} continuous responsive sweep`, async ({ page }) => {
  162 |     await page.emulateMedia({ colorScheme })
  163 |     await seed(page)
  164 |     const widths = [...new Set([640, 641, 1024, 1025, ...Array.from({ length: 41 }, (_, index) => 320 + index * 32)])]
  165 |     for (const section of ['chat', 'Bots', 'Rooms', 'LLM Endpoints', 'Plugins & MCP']) {
  166 |       if (section === 'chat') {
  167 |         await page.goto('/')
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
> 258 |     await page.goto('/')
      |                ^ Error: page.goto: Protocol error (Page.navigate): Cannot navigate to invalid URL
  259 |     await expect(page.getByRole('heading', { name: 'Sign-in required' })).toBeVisible()
  260 |     await assertAccessible(page)
  261 |     await assertContained(page)
  262 |     await expect(page).toHaveScreenshot(`sign-in-${colorScheme}-375.png`, { fullPage: true })
  263 |     await page.unroute('**/api/rooms')
  264 |     await page.route('**/api/bots', (route) => route.fulfill({ status: 500, json: { error: 'Settings unavailable' } }))
  265 |     await page.goto('/settings')
  266 |     await expect(page.getByRole('alert')).toHaveText('Settings unavailable')
  267 |     await assertAccessible(page)
  268 |     await assertContained(page)
  269 |     await expect(page).toHaveScreenshot(`settings-error-${colorScheme}-375.png`, { fullPage: true })
  270 |   })
  271 | }
  272 | 
```