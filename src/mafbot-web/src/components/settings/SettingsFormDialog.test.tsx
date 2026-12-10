import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { SettingsFormDialog } from './SettingsFormDialog'
import { serializeForm } from './settingsFormDirty'

afterEach(() => vi.clearAllMocks())

function Harness({
  onClose = vi.fn(),
  initial = { name: '' },
}: {
  onClose?: () => void
  initial?: { name: string }
}) {
  const [form, setForm] = useState(initial)
  return (
    <>
      <button type="button" onClick={onClose}>
        Behind
      </button>
      <SettingsFormDialog
        open
        title="Edit Thing"
        onClose={onClose}
        dirtyValue={serializeForm(form)}
      >
        {(api) => (
          <>
            <label htmlFor="thing-name">Thing Name</label>
            <input
              id="thing-name"
              value={form.name}
              onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
            />
            <button type="button" onClick={api.requestClose}>
              Cancel
            </button>
          </>
        )}
      </SettingsFormDialog>
    </>
  )
}

describe('SettingsFormDialog', () => {
  it('renders an accessible dialog titled by the prop and keeps the page behind it', () => {
    render(<Harness />)

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAttribute('aria-modal', 'true')
    expect(dialog).toHaveAccessibleName('Edit Thing')
    expect(screen.getByRole('button', { name: 'Behind' })).toBeInTheDocument()
  })

  it('closes on Escape when the form is untouched', () => {
    const onClose = vi.fn()
    render(<Harness onClose={onClose} />)

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('asks before discarding an edited form on Escape and keeps it open', () => {
    const onClose = vi.fn()
    render(<Harness onClose={onClose} />)

    fireEvent.change(screen.getByLabelText('Thing Name'), { target: { value: 'Draft' } })
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    expect(onClose).not.toHaveBeenCalled()
    expect(screen.getByRole('status', { name: 'Unsaved changes' })).toBeInTheDocument()
    expect(screen.getByLabelText('Thing Name')).toHaveValue('Draft')
  })

  it('discards and closes only after confirmation, and keeps editing on request', () => {
    const onClose = vi.fn()
    render(<Harness onClose={onClose} />)

    fireEvent.change(screen.getByLabelText('Thing Name'), { target: { value: 'Draft' } })
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }))

    expect(onClose).not.toHaveBeenCalled()
    expect(screen.queryByRole('status', { name: 'Unsaved changes' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    fireEvent.click(screen.getByRole('button', { name: /discard changes/i }))

    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('does not report dirty when the user types the original value back', () => {
    const onClose = vi.fn()
    render(<Harness onClose={onClose} initial={{ name: 'stable' }} />)

    const input = screen.getByLabelText('Thing Name')
    fireEvent.change(input, { target: { value: 'temp' } })
    fireEvent.change(input, { target: { value: 'stable' } })
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('leaves Escape to a nested dialog instead of closing the form too', () => {
    const onClose = vi.fn()
    render(
      <SettingsFormDialog open title="Outer" onClose={onClose} dirtyValue="" suspendClose>
        <div>content</div>
      </SettingsFormDialog>,
    )

    fireEvent.keyDown(screen.getAllByRole('dialog')[0], { key: 'Escape' })

    expect(onClose).not.toHaveBeenCalled()
  })

  it('returns focus to the trigger after an edit-and-close round trip', () => {
    function Wrapper() {
      const [open, setOpen] = useState(false)
      const [form, setForm] = useState({ name: '' })
      return (
        <>
          <button type="button" onClick={() => setOpen(true)}>
            Open editor
          </button>
          {open && (
            <SettingsFormDialog
              open
              title="Edit Thing"
              onClose={() => setOpen(false)}
              dirtyValue={serializeForm(form)}
            >
              {(api) => (
                <>
                  <label htmlFor="round-trip-name">Thing Name</label>
                  <input
                    id="round-trip-name"
                    value={form.name}
                    onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                  />
                  <button type="button" onClick={api.requestClose}>
                    Cancel
                  </button>
                </>
              )}
            </SettingsFormDialog>
          )}
        </>
      )
    }
    render(<Wrapper />)

    const trigger = screen.getByRole('button', { name: 'Open editor' })
    // Browsers focus a button on click; jsdom does not, and the dialog restores
    // whatever had focus when it mounted, so the click is made realistic here.
    trigger.focus()
    fireEvent.click(trigger)
    fireEvent.change(screen.getByLabelText('Thing Name'), { target: { value: 'Draft' } })
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    fireEvent.click(screen.getByRole('button', { name: /discard changes/i }))

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(trigger).toHaveFocus()
  })

  it('traps Tab inside the dialog', () => {
    render(<Harness />)

    const dialog = screen.getByRole('dialog')
    const close = screen.getByRole('button', { name: 'Close' })
    close.focus()
    // Tabbing back from the first control must wrap to the last one inside the panel.
    fireEvent.keyDown(close, { key: 'Tab', shiftKey: true })

    expect(dialog.contains(document.activeElement)).toBe(true)
  })
})

describe('serializeForm', () => {
  it('ignores key order and undefined values', () => {
    expect(serializeForm({ a: 1, b: 'x' })).toBe(serializeForm({ b: 'x', a: 1 }))
    expect(serializeForm({ a: 1 })).toBe(serializeForm({ a: 1, b: undefined }))
  })

  it('detects a real change', () => {
    expect(serializeForm({ a: 1 })).not.toBe(serializeForm({ a: 2 }))
  })

  it('returns focus to the field that was focused when the discard prompt is dismissed with Escape', () => {
    render(<Harness />)
    const input = screen.getByLabelText('Thing Name')
    input.focus()
    fireEvent.change(input, { target: { value: 'Dirty-Name' } })

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })
    expect(screen.getByRole('button', { name: 'Keep editing' })).toHaveFocus()
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    expect(screen.queryByRole('button', { name: 'Keep editing' })).not.toBeInTheDocument()
    expect(input).toHaveFocus()
  })

  it('returns focus to the field when "Keep editing" is activated', () => {
    render(<Harness />)
    const input = screen.getByLabelText('Thing Name')
    input.focus()
    fireEvent.change(input, { target: { value: 'Dirty-Name' } })
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })

    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }))

    expect(input).toHaveFocus()
  })
})
