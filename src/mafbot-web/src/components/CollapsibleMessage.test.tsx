import { describe, expect, it } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { CollapsibleMessage } from './CollapsibleMessage'

describe('CollapsibleMessage', () => {
  it('renders a short message as is, without a toggle', () => {
    render(<CollapsibleMessage text="short"><p>short</p></CollapsibleMessage>)
    expect(screen.getByText('short')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /show more/i })).not.toBeInTheDocument()
  })

  it('collapses a very long message and expands it on request', () => {
    const long = 'x'.repeat(5000)
    render(<CollapsibleMessage text={long}><p>{long}</p></CollapsibleMessage>)

    const toggle = screen.getByRole('button', { name: /show more/i })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(toggle)
    expect(screen.getByRole('button', { name: /show less/i })).toHaveAttribute('aria-expanded', 'true')
  })

  it('collapses a message with many lines', () => {
    const lines = Array.from({ length: 40 }, (_, i) => `line ${i}`).join('\n')
    render(<CollapsibleMessage text={lines}><p>{lines}</p></CollapsibleMessage>)
    expect(screen.getByRole('button', { name: /show more/i })).toBeInTheDocument()
  })
})
