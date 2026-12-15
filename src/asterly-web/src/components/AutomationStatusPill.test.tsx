import { describe, it, expect, vi, afterEach } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { AutomationStatusPill } from './AutomationStatusPill'

function appSettingsResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

const ROOM = '11111111-1111-1111-1111-111111111111'

/** Answers the app-wide switch and this room's automation view, as the endpoints do (the room GET also tags it). */
function stubAutomation(settings: {
  automationEnabled: boolean
  heartbeatEnabled: boolean
  heartbeatMinutes: number
  watchdogEnabled: boolean
  stallMinutes: number
}) {
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const url = String(input)
    if (url.endsWith('/api/app-settings')) {
      return appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: settings.automationEnabled })
    }
    return new Response(
      JSON.stringify({
        heartbeatEnabled: settings.heartbeatEnabled,
        heartbeatMinutes: settings.heartbeatMinutes,
        watchdogEnabled: settings.watchdogEnabled,
        stallMinutes: settings.stallMinutes,
      }),
      { status: 200, headers: { 'Content-Type': 'application/json', ETag: '"v1"' } },
    )
  })
}

/** Fails only the room automation read; the app-wide switch still answers so the two errors stay distinguishable. */
function stubAutomationFailure(settings: { automationEnabled: boolean }) {
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const url = String(input)
    if (url.endsWith('/api/app-settings')) {
      return appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: settings.automationEnabled })
    }
    return appSettingsResponse({ error: 'nope' }, 500)
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('AutomationStatusPill', () => {
  it('renders nothing while the master switch is on', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: true }),
    )
    render(<AutomationStatusPill />)
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1))
    expect(screen.queryByText('Paused app-wide')).toBeNull()
    expect(screen.queryByRole('alert')).toBeNull()
  })

  it('shows "Paused app-wide" as a live-region status when the master switch is off', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: false }),
    )
    render(<AutomationStatusPill />)
    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('Paused app-wide')
    // Named, so it is distinguishable from the orchestrator pill sitting next to it.
    expect(status).toHaveAttribute('aria-label', 'Automation: Paused app-wide')
    // Read-only indicator: it must not look like a control the operator can toggle here.
    expect(screen.queryByRole('button')).toBeNull()
    expect(status).not.toHaveAttribute('tabindex')
  })

  it('reports a failed check and retries instead of silently hiding the pill', async () => {
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(appSettingsResponse({ error: 'nope' }, 500))
      .mockResolvedValueOnce(appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: false }))
    render(<AutomationStatusPill />)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Could not check whether automation is paused.')

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
    await screen.findByRole('status')
    expect(screen.queryByRole('alert')).toBeNull()
  })

  it('names the room jobs that are running, with their intervals', async () => {
    stubAutomation({ automationEnabled: true, heartbeatEnabled: true, heartbeatMinutes: 30, watchdogEnabled: true, stallMinutes: 10 })
    render(<AutomationStatusPill roomId={ROOM} />)
    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('Heartbeat every 30 min')
    expect(status).toHaveTextContent('Watchdog after 10 min idle')
    // Announced with plain commas; the visible separator is decorative.
    expect(status).toHaveAttribute(
      'aria-label',
      'Room automation: Heartbeat every 30 min, Watchdog after 10 min idle',
    )
  })

  it('says a room with neither job configured will not resume on its own', async () => {
    stubAutomation({ automationEnabled: true, heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0 })
    render(<AutomationStatusPill roomId={ROOM} />)
    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('No automation: this room will not resume on its own')
    // WCAG 2.5.3: whatever name this pill carries must contain the visible text,
    // so voice control can act on what the operator reads on screen.
    expect(status).toHaveAccessibleName('No automation: this room will not resume on its own')
    expect(status.getAttribute('aria-label') ?? status.textContent).toContain(
      'this room will not resume on its own',
    )
    // A read-only indicator, like the paused pill: nothing to toggle from the header.
    expect(screen.queryByRole('button')).toBeNull()
    expect(status).not.toHaveAttribute('tabindex')
  })

  it('claims nothing while the room state is still loading', async () => {
    let release!: (value: Response) => void
    const pending = new Promise<Response>((resolve) => { release = resolve })
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = String(input)
      if (url.endsWith('/api/app-settings')) {
        return appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: true })
      }
      return pending
    })
    render(<AutomationStatusPill roomId={ROOM} />)
    await waitFor(() => expect(screen.queryByRole('status')).toBeNull())
    expect(screen.queryByText(/Heartbeat|Watchdog|off/i)).toBeNull()
    release(appSettingsResponse({ heartbeatEnabled: true, heartbeatMinutes: 15, watchdogEnabled: false, stallMinutes: 0 }))
    expect(await screen.findByRole('status')).toHaveTextContent('Heartbeat every 15 min')
  })

  it("does not read a room whose automation failed to load as having none", async () => {
    stubAutomationFailure({ automationEnabled: true })
    render(<AutomationStatusPill roomId={ROOM} />)
    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent("Could not check this room's automation.")
    expect(screen.queryByRole('status')).toBeNull()
  })

  it('lets the app-wide pause explain the room instead of listing its own intervals', async () => {
    stubAutomation({ automationEnabled: false, heartbeatEnabled: true, heartbeatMinutes: 30, watchdogEnabled: false, stallMinutes: 0 })
    render(<AutomationStatusPill roomId={ROOM} />)
    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('Paused app-wide')
    expect(status).not.toHaveTextContent('Heartbeat')
  })

  it('claims nothing about the room before the master switch resolves', async () => {
    // The room reply arriving first must not announce "running" and then flip to "Paused app-wide".
    let releaseSettings!: (value: Response) => void
    const pending = new Promise<Response>((resolve) => { releaseSettings = resolve })
    let roomResolved = false
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = String(input)
      if (url.endsWith('/api/app-settings')) return pending
      roomResolved = true
      return appSettingsResponse({ heartbeatEnabled: true, heartbeatMinutes: 30, watchdogEnabled: false, stallMinutes: 0 })
    })
    render(<AutomationStatusPill roomId={ROOM} />)
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
    await waitFor(() => expect(roomResolved).toBe(true))
    expect(screen.queryByRole('status')).toBeNull()
    releaseSettings(appSettingsResponse({ keepAwakeEnabled: false, automationEnabled: false }))
    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('Paused app-wide')
  })

  it('leaves the retry button focus ring on the theme token', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(appSettingsResponse({ error: 'nope' }, 500))
    render(<AutomationStatusPill />)
    await screen.findByRole('alert')
    const button = screen.getByRole('button', { name: 'Try again' })
    // A hard-coded outline colour would fail non-text contrast in the dark theme; the global
    // focus-visible rule (index.css) supplies a theme-aware ring only if nothing overrides it.
    expect(button.className).not.toMatch(/outline-/)
  })
})
