import { defineConfig } from '@playwright/test'

// Issue 607: transcript performance baseline. Separate config so the browser job's screenshots stay untouched and the
// measurements can be run or re-baselined on their own (`pnpm test:perf`).
export default defineConfig({
  testDir: './e2e',
  testMatch: 'perf.spec.ts',
  fullyParallel: false,
  workers: 1,
  timeout: 180_000,
  reporter: 'list',
  use: {
    actionTimeout: 10_000,
    baseURL: 'http://127.0.0.1:4174',
    browserName: 'chromium',
    reducedMotion: 'reduce',
    timezoneId: 'UTC',
    locale: 'en-US',
    trace: 'retain-on-failure',
  },
  webServer: {
    command: 'pnpm exec vite --host 127.0.0.1 --port 4174 --strictPort',
    url: 'http://127.0.0.1:4174',
    reuseExistingServer: false,
  },
})
