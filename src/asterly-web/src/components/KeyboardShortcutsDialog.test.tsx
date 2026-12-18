import { afterEach, describe, expect, it, vi } from 'vitest'
import { useState } from 'react'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { KeyboardShortcutsDialog } from './KeyboardShortcutsDialog'
import { SlideOver } from './ui/SlideOver/SlideOver'

// jsdom reports offsetParent as null for every element, which makes the dialogs'
// "is this control actually visible" filter drop all of them and the Tab trap inert.
// Reporting the parent instead reproduces a browser and lets the wrap be asserted.
const offsetParentDescriptor = {
  configurable: true,
  get(this: HTMLElement) {
    return this.parentElement ?? document.body
  },
}

describe('KeyboardShortcutsDialog', () => {
  afterEach(() => {
    Object.defineProperty(HTMLElement.prototype, 'offsetParent', {
      configurable: true,
      get: () => null,
    })
  })

  it('closes only itself when Escape is pressed over an open editor', async () => {
    // The bug: the shortcuts list never joined the shared layer stack, so the
    // editor underneath was still "topmost" and one Escape closed both layers.
    const closeEditor = vi.fn()
    function Harness() {
      const [showShortcuts, setShowShortcuts] = useState(false)
      return (
        <>
          <button type="button" onClick={() => setShowShortcuts(true)}>
            shortcuts
          </button>
          <SlideOver isOpen title="Room editor" onClose={closeEditor}>
            <label>
              Room name
              <input defaultValue="Istanbul" />
            </label>
          </SlideOver>
          {showShortcuts && <KeyboardShortcutsDialog onClose={() => setShowShortcuts(false)} />}
        </>
      )
    }
    render(<Harness />)

    fireEvent.click(screen.getByRole('button', { name: 'shortcuts' }))
    await screen.findByRole('dialog', { name: /keyboard shortcuts/i })
    expect(screen.getByRole('dialog', { name: 'Room editor' })).toBeInTheDocument()

    fireEvent.keyDown(document.activeElement ?? document.body, { key: 'Escape' })

    await waitFor(() =>
      expect(screen.queryByRole('dialog', { name: /keyboard shortcuts/i })).not.toBeInTheDocument(),
    )
    expect(closeEditor).not.toHaveBeenCalled()
    expect(screen.getByRole('dialog', { name: 'Room editor' })).toBeInTheDocument()
  })

  it('keeps Escape with the shortcuts list when the editor handler is still mounted', async () => {
    // One keystroke, one layer: the editor's own Escape handling must be ignored
    // while the list is on top of it, and take over again once the list closes.
    const closeEditor = vi.fn()
    function Harness() {
      const [showShortcuts, setShowShortcuts] = useState(false)
      return (
        <>
          <button type="button" onClick={() => setShowShortcuts(true)}>
            shortcuts
          </button>
          <SlideOver isOpen title="Room editor" onClose={closeEditor}>
            <label>
              Room name
              <input defaultValue="Istanbul" />
            </label>
          </SlideOver>
          {showShortcuts && <KeyboardShortcutsDialog onClose={() => setShowShortcuts(false)} />}
        </>
      )
    }
    render(<Harness />)
    fireEvent.click(screen.getByRole('button', { name: 'shortcuts' }))
    await screen.findByRole('dialog', { name: /keyboard shortcuts/i })

    fireEvent.keyDown(document, { key: 'Escape' })
    await waitFor(() =>
      expect(screen.queryByRole('dialog', { name: /keyboard shortcuts/i })).not.toBeInTheDocument(),
    )
    expect(closeEditor).not.toHaveBeenCalled()

    // The editor owns the keyboard again, so the next Escape is its own.
    fireEvent.keyDown(document, { key: 'Escape' })
    await waitFor(() => expect(closeEditor).toHaveBeenCalledTimes(1))
  })

  it('does not let Tab move focus into the dialog underneath', async () => {
    const closeEditor = vi.fn()
    function Harness() {
      const [showShortcuts, setShowShortcuts] = useState(false)
      return (
        <>
          <button type="button" onClick={() => setShowShortcuts(true)}>
            shortcuts
          </button>
          <SlideOver isOpen title="Room editor" onClose={closeEditor}>
            <label>
              Room name
              <input defaultValue="Istanbul" />
            </label>
          </SlideOver>
          {showShortcuts && <KeyboardShortcutsDialog onClose={() => setShowShortcuts(false)} />}
        </>
      )
    }
    render(<Harness />)
    fireEvent.click(screen.getByRole('button', { name: 'shortcuts' }))
    const list = await screen.findByRole('dialog', { name: /keyboard shortcuts/i })
    const editorInput = screen.getByLabelText('Room name')
    // Both layers expose a control named Close, so the list's own is scoped to the panel.
    const closeButton = within(list).getByRole('button', { name: 'Close' })
    closeButton.focus()

    // SlideOver forces focus to its own first control whenever the active element
    // is outside its panel, which is what pulled focus behind the list.
    fireEvent.keyDown(closeButton, { key: 'Tab' })
    expect(list.contains(document.activeElement)).toBe(true)
    expect(editorInput).not.toHaveFocus()

    fireEvent.keyDown(document.activeElement ?? document.body, { key: 'Tab', shiftKey: true })
    expect(list.contains(document.activeElement)).toBe(true)
    expect(editorInput).not.toHaveFocus()
  })

  it('cycles Tab inside the list', async () => {
    Object.defineProperty(HTMLElement.prototype, 'offsetParent', offsetParentDescriptor)
    const onClose = vi.fn()
    render(<KeyboardShortcutsDialog onClose={onClose} />)

    const list = await screen.findByRole('dialog', { name: /keyboard shortcuts/i })
    const closeButton = screen.getByRole('button', { name: 'Close' })
    closeButton.focus()
    // The list has a single control, so Tab must stay on it instead of escaping.
    fireEvent.keyDown(closeButton, { key: 'Tab' })
    expect(closeButton).toHaveFocus()
    expect(list).toBeInTheDocument()

    fireEvent.keyDown(closeButton, { key: 'Tab', shiftKey: true })
    expect(closeButton).toHaveFocus()
    expect(onClose).not.toHaveBeenCalled()
  })

  it('returns focus to the element that opened it', async () => {
    function Harness() {
      const [showShortcuts, setShowShortcuts] = useState(false)
      return (
        <>
          <button type="button" onClick={() => setShowShortcuts(true)}>
            shortcuts
          </button>
          {showShortcuts && <KeyboardShortcutsDialog onClose={() => setShowShortcuts(false)} />}
        </>
      )
    }
    render(<Harness />)
    const trigger = screen.getByRole('button', { name: 'shortcuts' })
    trigger.focus()
    fireEvent.click(trigger)
    await screen.findByRole('dialog', { name: /keyboard shortcuts/i })

    fireEvent.click(screen.getByRole('button', { name: 'Close' }))

    await waitFor(() =>
      expect(screen.queryByRole('dialog', { name: /keyboard shortcuts/i })).not.toBeInTheDocument(),
    )
    expect(trigger).toHaveFocus()
  })

  it('unlocks page scrolling again after closing', async () => {
    // The lock is ref-counted in the layer stack, so it is only released when the
    // dialog actually unmounts - a mock onClose that keeps it mounted proves nothing.
    function Harness() {
      const [showShortcuts, setShowShortcuts] = useState(true)
      return showShortcuts ? (
        <KeyboardShortcutsDialog onClose={() => setShowShortcuts(false)} />
      ) : null
    }
    render(<Harness />)
    await screen.findByRole('dialog', { name: /keyboard shortcuts/i })
    expect(document.body.style.overflow).toBe('hidden')

    fireEvent.click(screen.getByRole('button', { name: 'Close' }))

    await waitFor(() => expect(document.body.style.overflow).toBe(''))
    expect(screen.queryByRole('dialog', { name: /keyboard shortcuts/i })).not.toBeInTheDocument()
  })
})
