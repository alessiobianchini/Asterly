import { afterEach, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { AuditSettingsTab } from './AuditSettingsTab'

afterEach(() => vi.restoreAllMocks())

function stubDownload() {
  Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:x'), revokeObjectURL: vi.fn() })
  return vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})
}

it('exports with the active filters and reports success', async () => {
  const click = stubDownload()
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('id,createdAt\r\n', { headers: { 'Content-Type': 'text/csv' } }))
  render(<AuditSettingsTab />)

  fireEvent.change(screen.getByLabelText('From'), { target: { value: '2026-12-01' } })
  fireEvent.change(screen.getByLabelText('To'), { target: { value: '2026-12-05' } })
  fireEvent.change(screen.getByLabelText('Actor'), { target: { value: ' alice ' } })
  fireEvent.click(screen.getByRole('button', { name: 'Export CSV' }))

  expect(await screen.findByRole('status')).toHaveTextContent('Exported the audit log as CSV.')
  const url = new URL(String(fetchMock.mock.calls[0][0]), 'http://localhost')
  expect(url.pathname).toBe('/api/audit/export')
  expect(Object.fromEntries(url.searchParams)).toEqual({
    format: 'csv',
    from: '2026-12-01T00:00:00Z',
    to: '2026-12-05T23:59:59Z',
    actor: 'alice',
  })
  expect(click).toHaveBeenCalledOnce()
})

it('describes the actor filter with the values it can actually hold', () => {
  render(<AuditSettingsTab />)

  const actor = screen.getByLabelText('Actor')
  // 'e.g. alice' implied per-person attribution, which ADR 0013 rules out; typing a user name also
  // matches nothing, because the backend compares an exact string against a column that is null or 'system'.
  expect(actor).toHaveAttribute('placeholder', 'system, or blank')
  const hintId = actor.getAttribute('aria-describedby')
  expect(hintId).toBeTruthy()
  // The hint must sit outside the <label>, or it would become part of the input's accessible name.
  expect(document.querySelector(`label [id="${hintId}"]`)).toBeNull()
  expect(document.getElementById(hintId!)).toHaveTextContent(/system/i)
  expect(document.getElementById(hintId!)).toHaveTextContent(/one local user/i)
})

it('blocks an inverted date range', () => {
  render(<AuditSettingsTab />)

  fireEvent.change(screen.getByLabelText('From'), { target: { value: '2026-12-05' } })
  fireEvent.change(screen.getByLabelText('To'), { target: { value: '2026-12-01' } })

  expect(screen.getByRole('alert')).toHaveTextContent('must not be after')
  expect(screen.getByRole('button', { name: 'Export CSV' })).toBeDisabled()
  expect(screen.getByRole('button', { name: 'Export JSON' })).toBeDisabled()
})

it('shows the server error when the export fails', async () => {
  stubDownload()
  vi.spyOn(globalThis, 'fetch').mockResolvedValue(
    new Response('{"error":"from must not be after to."}', { status: 400, headers: { 'Content-Type': 'application/json' } }),
  )
  render(<AuditSettingsTab />)

  fireEvent.click(screen.getByRole('button', { name: 'Export JSON' }))

  await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('from must not be after to.'))
  expect(screen.getByRole('button', { name: 'Export JSON' })).toBeEnabled()
})
