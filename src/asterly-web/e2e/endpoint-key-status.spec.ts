import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'

const bot = {
  id: 'bot-1',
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
  createdAt: '2026-01-01T10:00:00Z',
}
const room = {
  id: 'room-1',
  name: '#release',
  maxConsecutiveTurns: 6,
  turboModeEnabled: false,
  bots: [bot],
  pluginBindingsJson: '[]',
  createdAt: bot.createdAt,
}

async function seedSettings(page: Page) {
  await page.route('**/api/**', async (route) => {
    const path = new URL(route.request().url()).pathname
    if (!path.startsWith('/api/')) return route.continue()

    let data: unknown = []
    if (path === '/api/rooms') data = [room]
    if (path === '/api/bots') data = [bot]
    if (path === '/api/endpoints') {
      data = [{
        id: 'endpoint-1',
        name: 'Production',
        provider: 'OpenAiCompatible',
        baseUrl: 'https://llm.example.com/v1',
        modelId: 'gpt-test',
        hasApiKey: true,
        isDefault: true,
        createdAt: '2026-12-01T10:00:00Z',
      }]
    }

    await route.fulfill({ json: data })
  })
}

async function assertContained(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
}

async function assertAccessible(page: Page) {
  await page.addStyleTag({ content: '*, *::before, *::after { transition: none !important; animation: none !important; }' })
  const result = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21aa']).analyze()
  expect(result.violations.map(({ id, nodes }) => ({ id, targets: nodes.map(({ target }) => target) }))).toEqual([])
}

test('a rejected endpoint key stays accessible and contained at 375px', async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 900 })
  await seedSettings(page)
  await page.route('**/api/endpoints/endpoint-1/discover-models', async (route) => {
    await route.fulfill({
      status: 502,
      contentType: 'application/problem+json',
      body: JSON.stringify({ title: 'Model discovery failed', detail: 'Upstream endpoint returned HTTP 401.' }),
    })
  })

  await page.goto('/settings')
  await page.getByRole('tab', { name: 'LLM Endpoints', exact: true }).click()
  await page.getByRole('button', { name: 'Discover Models', exact: true }).click()
  await expect(page.getByText('API key rejected', { exact: true })).toBeVisible()

  await assertContained(page)
  await assertAccessible(page)
  await expect(page).toHaveScreenshot('endpoint-rejected-375.png', { fullPage: true })
})
