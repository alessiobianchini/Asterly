import { fireEvent, render, screen } from '@testing-library/react'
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
})
