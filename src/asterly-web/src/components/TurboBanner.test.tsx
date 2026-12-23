import { fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { TurboBanner } from './TurboBanner'

describe('TurboBanner', () => {
  it('offers Turn off and Hide as separate actions', () => {
    const onTurnOff = vi.fn()
    const onHide = vi.fn()
    render(<TurboBanner onTurnOff={onTurnOff} onHide={onHide} />)

    fireEvent.click(screen.getByRole('button', { name: 'Hide' }))
    expect(onHide).toHaveBeenCalledTimes(1)
    expect(onTurnOff).not.toHaveBeenCalled()

    fireEvent.click(screen.getByRole('button', { name: 'Turn off' }))
    expect(onTurnOff).toHaveBeenCalledTimes(1)
  })

  // Issue 923: `TurboModePolicy` clamps the effective mode to `roomTurboModeEnabled && IsAllowed`, so a room whose
  // stored flag is still true under a managed `TurboMode:Allowed=false` runs nothing unsupervised. The strip may not
  // claim otherwise, and it may not offer a control that only announces.
  it('says the mode is managed instead of claiming tools run without approval', () => {
    render(<TurboBanner managed onTurnOff={vi.fn()} onHide={vi.fn()} />)

    const banner = screen.getByRole('region', { name: 'Turbo Mode is disabled' })
    expect(banner).toHaveTextContent(/disabled by your organization/i)
    expect(banner).not.toHaveTextContent(/without approval/i)
  })

  // #924 F2: clearing a stale flag must stay possible even when the organization forbids the mode, so the banner
  // keeps a real Turn off instead of deleting the only exit. RoomsEndpoints permits the off direction under a lock.
  it('keeps a working Turn off while the banner says the organization disabled the mode', () => {
    const onTurnOff = vi.fn()
    render(<TurboBanner managed onTurnOff={onTurnOff} onHide={vi.fn()} />)

    const turnOff = screen.getByRole('button', { name: 'Turn off' })
    expect(turnOff).toBeEnabled()
    fireEvent.click(turnOff)
    expect(onTurnOff).toHaveBeenCalledTimes(1)
  })

  it('keeps the ordinary copy and both actions when nothing is managed', () => {
    const onTurnOff = vi.fn()
    render(<TurboBanner managed={false} onTurnOff={onTurnOff} onHide={vi.fn()} />)

    const banner = screen.getByRole('region', { name: 'Turbo Mode is on' })
    expect(banner).toHaveTextContent('Turbo Mode: tools run without approval')
    fireEvent.click(within(banner).getByRole('button', { name: 'Turn off' }))
    expect(onTurnOff).toHaveBeenCalledTimes(1)
  })
})
