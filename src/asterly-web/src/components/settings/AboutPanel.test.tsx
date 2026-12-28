import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { AboutPanel } from './AboutPanel'
import { fetchSystemAbout } from '../../api/client'

vi.mock('../../api/client', () => ({ fetchSystemAbout: vi.fn() }))

afterEach(() => {
  vi.clearAllMocks()
})

const about = { name: 'Asterly', version: '1.17.54', commit: 'abcdef1234567890', license: 'MIT' }

describe('AboutPanel', () => {
  it('shows a loading state, then version, short commit and licence', async () => {
    vi.mocked(fetchSystemAbout).mockResolvedValue(about)
    render(<AboutPanel />)

    expect(screen.getByRole('status')).toHaveTextContent(/loading/i)
    expect(await screen.findByText('1.17.54')).toBeInTheDocument()
    expect(screen.getByText('abcdef1')).toBeInTheDocument()
    expect(screen.getByText('MIT')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: /about asterly/i })).toBeInTheDocument()
  })

  it('shows an error with a retry when the lookup fails', async () => {
    vi.mocked(fetchSystemAbout).mockRejectedValueOnce(new Error('boom'))
    render(<AboutPanel />)

    expect(await screen.findByRole('alert')).toHaveTextContent('boom')
    vi.mocked(fetchSystemAbout).mockResolvedValue(about)
    fireEvent.click(screen.getByRole('button', { name: /try again/i }))
    expect(await screen.findByText('1.17.54')).toBeInTheDocument()
  })

  it('links to documentation, releases, issues and security policy in a new tab', async () => {
    vi.mocked(fetchSystemAbout).mockResolvedValue(about)
    render(<AboutPanel />)
    await screen.findByText('1.17.54')

    const base = 'https://github.com/alessiobianchini/Asterly'
    const expected: Record<string, string> = {
      Documentation: `${base}/blob/main/docs/README.md`,
      'Release notes': `${base}/releases`,
      'Report an issue': `${base}/issues`,
      'Security policy': `${base}/security/policy`,
    }
    for (const [name, href] of Object.entries(expected)) {
      const link = screen.getByRole('link', { name: new RegExp(name, 'i') })
      expect(link).toHaveAttribute('href', href)
      expect(link).toHaveAttribute('target', '_blank')
      expect(link).toHaveAttribute('rel', 'noopener noreferrer')
    }
  })

  it('copies the version info', async () => {
    vi.mocked(fetchSystemAbout).mockResolvedValue(about)
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    render(<AboutPanel />)
    await screen.findByText('1.17.54')

    fireEvent.click(screen.getByRole('button', { name: /copy version info/i }))

    await waitFor(() => expect(writeText).toHaveBeenCalledWith('Asterly 1.17.54 (commit abcdef1), MIT licence'))
    expect(await screen.findByRole('button', { name: /copied/i })).toBeInTheDocument()
  })

  it('omits the commit when the build has none', async () => {
    vi.mocked(fetchSystemAbout).mockResolvedValue({ ...about, commit: null })
    render(<AboutPanel />)
    await screen.findByText('1.17.54')
    expect(screen.queryByText('Commit')).not.toBeInTheDocument()
  })
})
