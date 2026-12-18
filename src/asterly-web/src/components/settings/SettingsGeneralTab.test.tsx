import { expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { SettingsGeneralTab } from './SettingsGeneralTab'

function setupFetch(rooms: { id: string, name: string, isDirect: boolean }[] = [], allowedRoomIds: string[] = []) {
  const bridge = {
    enabled: false,
    writeEnabled: false,
    tokenConfigured: false,
    secretUnreadable: false,
    boundRoomId: null,
    allowedChatIds: [],
    allowedRoomIds,
    pairingCodeActive: false,
  }
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    if (url.endsWith('/api/rooms')) {
      return new Response(JSON.stringify(rooms), { headers: { 'Content-Type': 'application/json' } })
    }
    if (url.endsWith('/api/app-settings')) {
      const body = init?.method === 'PUT' ? String(init.body) : '{"keepAwakeEnabled":false,"automationEnabled":false}'
      return new Response(body, {
        headers: { 'Content-Type': 'application/json' },
      })

    }
    if (url.endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT') {
      Object.assign(bridge, JSON.parse(String(init.body)))
    }
    return new Response(JSON.stringify(bridge), {
      headers: { 'Content-Type': 'application/json' },
    })
  })
}

it('loads and saves the keep-awake setting', async () => {
  const fetchMock = setupFetch()
  render(<SettingsGeneralTab />)
  const checkbox = await screen.findByRole('checkbox', { name: /keep windows awake/i })
  await waitFor(() => expect(checkbox).toBeEnabled())
  expect(checkbox).not.toBeChecked()

  fireEvent.click(checkbox)

  await waitFor(() => expect(checkbox).toBeChecked())
  const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
  expect(put?.[1]?.body).toBe('{"keepAwakeEnabled":true}')
  fetchMock.mockRestore()
})

it('keeps Telegram room runs off by default and saves the separate write switch', async () => {
  const fetchMock = setupFetch()
  render(<SettingsGeneralTab />)

  const bridgeEnabled = await screen.findByRole('checkbox', { name: /enable telegram bridge/i })
  const writeEnabled = screen.getByRole('checkbox', { name: /allow telegram messages to start room runs/i })
  expect(writeEnabled).not.toBeChecked()
  expect(writeEnabled).toBeDisabled()

  fireEvent.click(bridgeEnabled)
  await waitFor(() => expect(writeEnabled).toBeEnabled())
  fireEvent.click(writeEnabled)
  fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

  await waitFor(() => {
    const put = fetchMock.mock.calls.find(([url, init]) =>
      String(url).endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT')
    expect(put?.[1]?.body).toContain('"writeEnabled":true')
  })
  fetchMock.mockRestore()
})

it('shows allowed rooms next to the bound room and saves the selection', async () => {
  const fetchMock = setupFetch([
    { id: 'room-a', name: 'Alpha', isDirect: false },
    { id: 'room-b', name: 'Beta', isDirect: false },
  ], ['room-a'])
  render(<SettingsGeneralTab />)

  const alpha = await screen.findByRole('checkbox', { name: /alpha/i })
  const beta = screen.getByRole('checkbox', { name: /beta/i })
  expect(alpha).toBeChecked()
  expect(beta).not.toBeChecked()
  fireEvent.click(beta)
  fireEvent.click(screen.getByRole('button', { name: /save bridge/i }))

  await waitFor(() => {
    const put = fetchMock.mock.calls.find(([url, init]) =>
      String(url).endsWith('/api/chat-bridge/telegram') && init?.method === 'PUT')
    expect(JSON.parse(String(put?.[1]?.body)).allowedRoomIds).toEqual(['room-a', 'room-b'])
  })
  fetchMock.mockRestore()
})
