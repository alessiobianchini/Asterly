import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { SystemDoctorPanel } from './SystemDoctorPanel'
import { downloadSupportBundle, fetchSystemDoctor } from '../../api/client'
import type { SystemDoctorReport } from '../../types/api'

vi.mock('../../api/client', () => ({
  fetchSystemDoctor: vi.fn(),
  downloadSupportBundle: vi.fn(),
}))

afterEach(() => {
  vi.clearAllMocks()
})

const report: SystemDoctorReport = {
  status: 'error',
  checkedAt: '2026-12-04T10:00:00Z',
  checks: [
    { id: 'database', category: 'database', name: 'Database', status: 'ok', message: 'SQLite database is reachable.' },
    { id: 'llm:1', category: 'llm', name: 'LLM: primary', status: 'error', message: "LLM endpoint 'primary' (default) is unreachable." },
    { id: 'workspace:1:0', category: 'workspace', name: 'Workspace: api', status: 'warn', message: "Room 'api' folder 'repo' has 2 uncommitted change(s)." },
  ],
}

describe('SystemDoctorPanel', () => {
  it('does not run checks until asked', () => {
    render(<SystemDoctorPanel />)

    expect(fetchSystemDoctor).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: /run diagnostics/i })).toBeInTheDocument()
  })

  it('shows the overall status and each check after running', async () => {
    vi.mocked(fetchSystemDoctor).mockResolvedValue(report)
    render(<SystemDoctorPanel />)

    fireEvent.click(screen.getByRole('button', { name: /run diagnostics/i }))

    const list = await screen.findByRole('list', { name: /diagnostic checks/i })
    expect(within(list).getAllByRole('listitem')).toHaveLength(3)
    expect(screen.getByText(/1 error, 1 warning/i)).toBeInTheDocument()
    expect(within(list).getByText(/'primary' \(default\) is unreachable/)).toBeInTheDocument()
    expect(within(list).getByLabelText('error')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /run again/i })).toBeInTheDocument()
  })

  it('shows when the checks last ran', async () => {
    vi.mocked(fetchSystemDoctor).mockResolvedValue(report)
    render(<SystemDoctorPanel />)

    expect(screen.queryByText(/last run/i)).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /run diagnostics/i }))

    const stamp = (await screen.findByText(/last run/i)).querySelector('time')
    expect(stamp).toHaveAttribute('datetime', report.checkedAt)
  })

  it('reports a healthy system', async () => {
    vi.mocked(fetchSystemDoctor).mockResolvedValue({ ...report, status: 'ok', checks: [report.checks[0]] })
    render(<SystemDoctorPanel />)

    fireEvent.click(screen.getByRole('button', { name: /run diagnostics/i }))

    expect(await screen.findByText(/all checks passed/i)).toBeInTheDocument()
  })

  it('shows an alert when the request fails', async () => {
    vi.mocked(fetchSystemDoctor).mockRejectedValue(new Error('HTTP 500'))
    render(<SystemDoctorPanel />)

    fireEvent.click(screen.getByRole('button', { name: /run diagnostics/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent('HTTP 500')
  })

  it('downloads the support bundle without running the checks', async () => {
    vi.mocked(downloadSupportBundle).mockResolvedValue(new Blob(['zip']))
    const createUrl = vi.fn(() => 'blob:x')
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: createUrl, revokeObjectURL: vi.fn() }))
    render(<SystemDoctorPanel />)

    fireEvent.click(screen.getByRole('button', { name: /download support bundle/i }))

    await waitFor(() => expect(createUrl).toHaveBeenCalled())
    expect(downloadSupportBundle).toHaveBeenCalledTimes(1)
    expect(fetchSystemDoctor).not.toHaveBeenCalled()
  })

  it('shows an alert when the support bundle fails', async () => {
    vi.mocked(downloadSupportBundle).mockRejectedValue(new Error('HTTP 500'))
    render(<SystemDoctorPanel />)

    fireEvent.click(screen.getByRole('button', { name: /download support bundle/i }))

    expect(await screen.findByRole('alert')).toHaveTextContent('HTTP 500')
  })
})
