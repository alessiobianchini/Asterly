import { describe, it, expect, vi, afterEach } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { AutomationStatusPill } from './AutomationStatusPill'

function appSettingsResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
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
})
