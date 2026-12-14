import { test, expect } from '@playwright/test'
import { spawn, type ChildProcess } from 'node:child_process'
import { createServer, type Server } from 'node:http'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

let api: ChildProcess | undefined
let vite: ChildProcess | undefined
let llm: Server | undefined
let directory: string
let apiUrl: string
let webUrl: string
let token: string
let roomId: string
let researcher: { id: string; name: string; llmEndpointId: string }

async function unusedPort(): Promise<number> {
  const server = createServer()
  await new Promise<void>((ok, fail) => server.listen(0, '127.0.0.1', ok).once('error', fail))
  const address = server.address()
  if (!address || typeof address === 'string') throw new Error('No TCP port assigned')
  const port = address.port
  await new Promise<void>((ok, fail) => server.close((error) => error ? fail(error) : ok()))
  return port
}

async function waitForServer(url: string, process: ChildProcess) {
  for (let attempt = 0; attempt < 200; attempt++) {
    if (process.exitCode !== null || process.signalCode !== null) {
      throw new Error(`Server exited: ${process.exitCode ?? process.signalCode}`)
    }
    try {
      if ((await fetch(url)).ok) return
    } catch {
      // The process has not bound its port yet.
    }
    await delay(100)
  }
  throw new Error(`Server did not start: ${url}`)
}

async function apiRequest(path: string, init?: RequestInit) {
  const response = await fetch(`${apiUrl}${path}`, {
    ...init,
    headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
  })
  if (!response.ok) throw new Error(`${path}: HTTP ${response.status}: ${await response.text()}`)
  return response
}

test.beforeAll(async () => {
  directory = await mkdtemp(join(tmpdir(), 'mafbot-e2e-'))
  llm = createServer(async (req, res) => {
    if (req.method !== 'POST' || req.url !== '/api/chat') {
      res.writeHead(404).end()
      return
    }
    const chunks: Buffer[] = []
    for await (const chunk of req) chunks.push(Buffer.from(chunk))
    const body = JSON.parse(Buffer.concat(chunks).toString()) as {
      stream: boolean
      messages: { content?: string }[]
    }
    res.setHeader('Content-Type', body.stream ? 'application/x-ndjson' : 'application/json')
    if (!body.stream) {
      res.end(JSON.stringify({ message: { role: 'assistant', content: 'DONE' } }))
    } else if (body.messages.some((message) => message.content?.includes('hold the run'))) {
      res.write(JSON.stringify({ message: { role: 'assistant', content: 'Working on it' }, done: false }) + '\n')
    } else {
      res.end(JSON.stringify({ message: { role: 'assistant', content: 'Deterministic E2E reply' }, done: true }) + '\n')
    }
  })
  await new Promise<void>((ok, fail) => llm!.listen(0, '127.0.0.1', ok).once('error', fail))
  const llmAddress = llm.address()
  if (!llmAddress || typeof llmAddress === 'string') throw new Error('No LLM port assigned')

  apiUrl = `http://127.0.0.1:${await unusedPort()}`
  do {
    webUrl = `http://127.0.0.1:${await unusedPort()}`
  } while (webUrl === apiUrl)
  const apiDll = resolve('../Asterly.Api/bin/Release/net11.0/Asterly.Api.dll')
  api = spawn('dotnet', [apiDll, '--urls', apiUrl], {
    cwd: resolve('../Asterly.Api'),
    env: {
      ...process.env,
      ASPNETCORE_ENVIRONMENT: 'Development',
      Logging__LogLevel__Default: 'Warning',
      Logging__LogLevel__Microsoft: 'Warning',
      Cors__AllowedOrigins__0: webUrl,
      ConnectionStrings__DefaultConnection: `Data Source=${join(directory, 'test.db')}`,
      DataProtection__KeysPath: join(directory, 'keys'),
      Wiki__RootPath: join(directory, 'wiki'),
    },
    stdio: 'inherit',
  })
  await waitForServer(`${apiUrl}/health`, api)
  token = (await readFile(join(directory, 'keys', 'access-token'), 'utf8')).trim()
  const endpoints = await (await apiRequest('/api/endpoints')).json() as { id: string; name: string }[]
  const endpoint = endpoints[0]
  await apiRequest(`/api/endpoints/${endpoint.id}`, {
    method: 'PUT',
    body: JSON.stringify({ name: endpoint.name, provider: 'Ollama', baseUrl: `http://127.0.0.1:${llmAddress.port}`, apiKey: 'secret-only-e2e-key', modelId: 'test', isDefault: true }),
  })
  const rooms = await (await apiRequest('/api/rooms')).json() as { id: string }[]
  roomId = rooms[0].id
  const bots = await (await apiRequest('/api/bots')).json() as typeof researcher[]
  const foundResearcher = bots.find((bot) => bot.name === 'Researcher')
  if (!foundResearcher) throw new Error('Researcher bot not seeded')
  researcher = foundResearcher

  vite = spawn(process.execPath, [resolve('node_modules/vite/bin/vite.js'), '--host', '127.0.0.1', '--port', new URL(webUrl).port, '--strictPort'], {
    env: { ...process.env, ASTERLY_API_HTTP: apiUrl, VITE_API_BASE_URL: '' },
    stdio: 'inherit',
  })
  await waitForServer(webUrl, vite)
})

test.afterAll(async () => {
  for (const child of [vite, api]) {
    if (child && child.exitCode === null && child.signalCode === null) {
      const exited = new Promise<void>((ok) => child.once('exit', () => ok()))
      child.kill()
      await exited
    }
  }
  if (llm) {
    llm.closeAllConnections()
    await new Promise<void>((ok, fail) => llm!.close((error) => error ? fail(error) : ok()))
  }
  if (directory) await rm(directory, { recursive: true, force: true })
})

test.beforeEach(async ({ context }) => {
  // The cookie carries a server-side session id, never the token (issue 586), so the browser signs in through the
  // real endpoint. maxRedirects: 0 keeps the answer at the 302 that carries the Set-Cookie.
  const response = await context.request.post(`${apiUrl}/auth/login`, { form: { token }, maxRedirects: 0 })
  const setCookie = response.headersArray().find((header) => header.name.toLowerCase() === 'set-cookie')?.value.split(';')[0]
  if (response.status() !== 302 || !setCookie) throw new Error(`e2e sign-in failed: HTTP ${response.status()}`)
  const separator = setCookie.indexOf('=')
  await context.addCookies([{
    name: setCookie.slice(0, separator).trim(),
    value: setCookie.slice(separator + 1).trim(),
    url: webUrl,
  }])
})

async function setApprovalPolicy(policy: string) {
  await apiRequest(`/api/bots/${researcher.id}`, {
    method: 'PUT',
    body: JSON.stringify({ name: researcher.name, llmEndpointId: researcher.llmEndpointId, approvalPolicy: policy }),
  })
}

test('send message streams and persists the response', async ({ page }) => {
  await setApprovalPolicy('None')
  await page.goto(webUrl)
  const input = page.getByPlaceholder(/message #general/i)
  await input.fill('@Researcher send an update')
  await input.press('Enter')
  await expect(page.locator('#conversation').getByText('Deterministic E2E reply')).toBeVisible()
  await expect.poll(async () => {
    const messages = await (await apiRequest(`/api/rooms/${roomId}/messages`)).json() as { content: string }[]
    return messages.some((message: { content: string }) => message.content === 'Deterministic E2E reply')
  }).toBe(true)
})

test('approval resumes the real run', async ({ page }) => {
  await setApprovalPolicy('Always')
  const previous = await (await apiRequest(`/api/rooms/${roomId}/messages`)).json() as { content: string }[]
  const previousReplies = previous.filter((message: { content: string }) => message.content === 'Deterministic E2E reply').length
  await page.goto(webUrl)
  const input = page.getByPlaceholder(/message #general/i)
  await input.fill('@Researcher draft a plan')
  await input.press('Enter')
  await expect(page.locator('#conversation').getByText('Researcher requests approval')).toBeVisible()
  await page.getByRole('button', { name: /^Approve/ }).click()
  await expect.poll(async () => {
    const approvals = await (await apiRequest(`/api/rooms/${roomId}/approvals`)).json() as { status: string }[]
    return approvals.some((approval: { status: string }) => approval.status === 'Approved')
  }).toBe(true)
  await expect(page.getByRole('button', { name: 'Stop', exact: true })).not.toBeVisible()
  await expect.poll(async () => {
    const messages = await (await apiRequest(`/api/rooms/${roomId}/messages`)).json() as { content: string }[]
    return messages.filter((message: { content: string }) => message.content === 'Deterministic E2E reply').length
  }).toBe(previousReplies + 1)
})

test('Stop cancels the real active run', async ({ page }) => {
  await setApprovalPolicy('None')
  await page.goto(webUrl)
  const input = page.getByPlaceholder(/message #general/i)
  await input.fill('@Researcher hold the run')
  await input.press('Enter')
  await expect(page.getByText('Working on it')).toBeVisible()
  expect((await (await apiRequest(`/api/rooms/${roomId}/status`)).json() as { isRunning: boolean }).isRunning).toBe(true)
  await page.getByRole('button', { name: 'Stop', exact: true }).click()
  await expect(input).toBeEnabled()
  await expect.poll(async () =>
    (await (await apiRequest(`/api/rooms/${roomId}/status`)).json() as { isRunning: boolean }).isRunning,
  ).toBe(false)
})

test('export downloads the real settings bundle without secrets', async ({ page }) => {
  await page.goto(`${webUrl}/settings?tab=transfer`)
  const button = page.getByRole('button', { name: 'Export Settings' })
  await expect(button).toBeEnabled()
  const downloadPromise = page.waitForEvent('download')
  await button.click()
  const download = await downloadPromise
  const stream = await download.createReadStream()
  const chunks: Buffer[] = []
  for await (const chunk of stream) chunks.push(Buffer.from(chunk))
  const bundle = JSON.parse(Buffer.concat(chunks).toString())
  expect(bundle.schemaVersion).toBe(1)
  expect(bundle.includesSecrets).toBe(false)
  expect(bundle.rooms.some((room: { name: string }) => room.name === '#general')).toBe(true)
  expect(JSON.stringify(bundle)).not.toContain('secret-only-e2e-key')
})

test('wiki quick open traps Tab, closes on Escape and restores focus', async ({ page }) => {
  await page.goto(`${webUrl}/wiki`)
  const opener = page.getByRole('button', { name: /quick open/i }).first()
  await opener.focus()
  await page.keyboard.press('Control+p')
  const search = page.getByRole('combobox', { name: 'Quick open search' })
  await expect(search).toBeFocused()
  await page.keyboard.press('Tab')
  await expect(search).toBeFocused()
  await page.keyboard.press('Shift+Tab')
  await expect(search).toBeFocused()
  await page.keyboard.press('Escape')
  await expect(page.getByRole('dialog', { name: 'Quick open wiki page' })).toBeHidden()
  await expect(opener).toBeFocused()
})
