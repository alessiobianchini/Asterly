import { expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { SettingsGeneralTab } from './SettingsGeneralTab'

it('loads and saves the keep-awake setting', async () => {
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (_url, init) =>
    new Response(init?.method === 'PUT' ? String(init.body) : '{"keepAwakeEnabled":false}', {
      headers: { 'Content-Type': 'application/json' },
    }))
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
