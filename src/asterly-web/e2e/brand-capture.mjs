// Brand screenshots for docs/assets. Run manually: `node e2e/brand-capture.mjs` from src/asterly-web after
// `dotnet build -c Release src/Asterly.Api`. It is not a test (no *.spec name), so no suite picks it up.
// Like flows.spec.ts it starts its own API on a temporary SQLite database, its own Vite server and a scripted
// LLM stub. It never touches an installed Asterly or %LOCALAPPDATA%\MAFBot.
import { chromium } from '@playwright/test'
import { spawn } from 'node:child_process'
import { createServer } from 'node:http'
import { mkdtemp, readFile, rm, mkdir } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

const out = resolve('../../docs/assets')
const replies = [
  'Two options. Build the CSV in the browser from the rows already loaded (no API change, but only the visible page), or stream it from a new endpoint for the active filters (one extra route, covers every row).',
  'I would stream it: GET /reports/export.csv reuses the existing filter model as query parameters and keeps memory flat for large reports.',
  'Two risks. Cells starting with = + - or @ run as formulas in a spreadsheet, so they need escaping. And a huge export needs a row limit and a clear error, not a timeout.',
  'I will add the streaming endpoint with formula escaping and a 100,000-row limit, then hand the test over to Tester.',
]
let queue = [...replies]

const free = async () => {
  const s = createServer()
  await new Promise((ok) => s.listen(0, '127.0.0.1', ok))
  const p = s.address().port
  await new Promise((ok) => s.close(ok))
  return p
}
const waitFor = async (url, proc) => {
  for (let i = 0; i < 300; i++) {
    if (proc.exitCode !== null) throw new Error('server exited')
    try { if ((await fetch(url)).ok) return } catch { /* not up yet */ }
    await delay(100)
  }
  throw new Error(`no server: ${url}`)
}

const dir = await mkdtemp(join(tmpdir(), 'asterly-brand-'))
const llm = createServer(async (req, res) => {
  const chunks = []
  for await (const c of req) chunks.push(c)
  const body = JSON.parse(Buffer.concat(chunks).toString())
  res.setHeader('Content-Type', body.stream ? 'application/x-ndjson' : 'application/json')
  if (!body.stream) return void res.end(JSON.stringify({ message: { role: 'assistant', content: 'DONE' } }))
  const text = queue.shift() ?? 'Noted.'
  res.end(JSON.stringify({ message: { role: 'assistant', content: text }, done: true }) + '\n')
})
await new Promise((ok) => llm.listen(0, '127.0.0.1', ok))
const apiUrl = `http://127.0.0.1:${await free()}`
const webUrl = `http://127.0.0.1:${await free()}`
const api = spawn('dotnet', [resolve('../Asterly.Api/bin/Release/net11.0/Asterly.Api.dll'), '--urls', apiUrl], {
  cwd: resolve('../Asterly.Api'),
  env: {
    ...process.env, ASPNETCORE_ENVIRONMENT: 'Development', Logging__LogLevel__Default: 'Warning',
    Cors__AllowedOrigins__0: webUrl,
    ConnectionStrings__DefaultConnection: `Data Source=${join(dir, 'test.db')}`,
    DataProtection__KeysPath: join(dir, 'keys'), Wiki__RootPath: join(dir, 'wiki'),
  },
  stdio: 'inherit',
})
let vite
try {
  await waitFor(`${apiUrl}/health`, api)
  const token = (await readFile(join(dir, 'keys', 'access-token'), 'utf8')).trim()
  const call = async (path, method = 'GET', body) => {
    const r = await fetch(`${apiUrl}${path}`, { method, headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' }, body: body ? JSON.stringify(body) : undefined })
    if (!r.ok) throw new Error(`${path}: ${r.status} ${await r.text()}`)
    return r.status === 204 ? null : r.json().catch(() => null)
  }
  const [ep] = await call('/api/endpoints')
  await call(`/api/endpoints/${ep.id}`, 'PUT', { name: 'Local model', provider: 'Ollama', baseUrl: `http://127.0.0.1:${llm.address().port}`, apiKey: 'demo-key', modelId: 'llama3.1:8b', isDefault: true })
  const bots = await call('/api/bots')
  const bot = (n) => bots.find((b) => b.name === n)
  const setPolicy = (n, approvalPolicy) => call(`/api/bots/${bot(n).id}`, 'PUT', { name: n, llmEndpointId: bot(n).llmEndpointId, approvalPolicy })
  await setPolicy('Developer', 'Always')
  await setPolicy('Tester', 'Always')
    await call('/api/rooms', 'POST', { name: '#reports-export', botIds: ['Researcher', 'Architect', 'Critic', 'Developer', 'Tester'].map((n) => bot(n).id), mentionOnly: true })

  vite = spawn(process.execPath, [resolve('node_modules/vite/bin/vite.js'), '--host', '127.0.0.1', '--port', new URL(webUrl).port, '--strictPort'], {
    env: { ...process.env, ASTERLY_API_HTTP: apiUrl, VITE_API_BASE_URL: '' }, stdio: 'inherit',
  })
  await waitFor(webUrl, vite)

  const browser = await chromium.launch()
  const context = await browser.newContext({ viewport: { width: 1440, height: 1400 }, colorScheme: 'light' })
  const login = await context.request.post(`${apiUrl}/auth/login`, { form: { token }, maxRedirects: 0 })
  const cookie = login.headersArray().find((h) => h.name.toLowerCase() === 'set-cookie').value.split(';')[0]
  const i = cookie.indexOf('=')
  await context.addCookies([{ name: cookie.slice(0, i).trim(), value: cookie.slice(i + 1).trim(), url: webUrl }])
  const page = await context.newPage()
  await page.goto(webUrl)
  await page.getByText('#reports-export').first().click()
  const input = page.getByPlaceholder(/message #reports-export/i)
  const say = async (text, settle) => {
    await input.fill(text)
    await input.press('Enter')
    await page.locator('#conversation').getByText(settle).first().waitFor({ timeout: 30000 })
  }
  await say('@Researcher We want a CSV export on the reports page. What are the options?', 'covers every row')
  await say('@Architect Which option fits our API best?', 'keeps memory flat')
  await say('@Critic What could go wrong with that?', 'not a timeout')
  await say('@Developer Please implement the streaming endpoint.', 'Developer requests approval')
  await delay(800)
  await mkdir(out, { recursive: true })
  await page.screenshot({ path: join(out, 'screenshot-chat.png') })
  for (const tab of (process.env.BRAND_TABS ?? 'bots').split(',')) {
    await page.goto(`${webUrl}/settings?tab=${tab}`)
    await delay(2500)
    await page.screenshot({ clip: { x: 0, y: 0, width: 1440, height: 1000 }, path: join(process.env.BRAND_OUT ?? out, tab === 'bots' && !process.env.BRAND_TABS ? 'screenshot-settings.png' : `settings-${tab}.png`) })
  }
  await browser.close()
} finally {
  for (const p of [vite, api]) if (p && p.exitCode === null) p.kill()
  llm.closeAllConnections(); llm.close()
  await delay(500)
  await rm(dir, { recursive: true, force: true }).catch(() => {})
}
