import { useState } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { LimitedTextarea } from './LimitedTextarea'

function Form({ onSave }: { onSave: () => void }) {
  const [text, setText] = useState('')
  return (
    <form onSubmit={(e) => { e.preventDefault(); onSave() }}>
      <label htmlFor="notes">Notes</label>
      <LimitedTextarea id="notes" limit={10} value={text} onChange={(e) => setText(e.target.value)} />
      <button type="submit">Save</button>
    </form>
  )
}

describe('LimitedTextarea', () => {
  it('keeps a text that is too long, says so, and blocks the save until it fits', () => {
    const onSave = vi.fn()
    render(<Form onSave={onSave} />)
    const field = screen.getByLabelText<HTMLTextAreaElement>('Notes')

    fireEvent.change(field, { target: { value: 'twelve chars' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    expect(field.value).toBe('twelve chars')
    expect(field.hasAttribute('maxlength')).toBe(false)
    expect(field.getAttribute('aria-invalid')).toBe('true')
    expect(screen.getByRole('alert').textContent).toMatch(/too long to save/i)
    expect(document.getElementById(field.getAttribute('aria-describedby')!)?.textContent).toBe('12 of 10 characters')
    expect(onSave).not.toHaveBeenCalled()

    fireEvent.change(field, { target: { value: 'ten chars!' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    expect(screen.queryByRole('alert')).toBeNull()
    expect(onSave).toHaveBeenCalledTimes(1)
  })

  it('stays quiet while the text is far from the limit', () => {
    render(<Form onSave={vi.fn()} />)
    fireEvent.change(screen.getByLabelText('Notes'), { target: { value: 'short' } })
    expect(screen.queryByText(/characters/)).toBeNull()
  })
})
