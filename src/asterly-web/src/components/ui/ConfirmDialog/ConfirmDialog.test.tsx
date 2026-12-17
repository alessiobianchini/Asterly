import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { ConfirmProvider, useConfirm, type ConfirmOptions } from './ConfirmDialog'

/** Opens a confirmation through the same hook the pages use. */
function Trigger({ options }: { options?: Partial<ConfirmOptions> } = {}) {
  const confirm = useConfirm()
  return (
    <button
      onClick={() => {
        void confirm({
          title: 'Delete the bot Aria',
          message: 'Aria will lose its endpoint and stop replying.',
          ...options,
        }).then((confirmed) => results.push(confirmed))
      }}
    >
      delete
    </button>
  )
}

// Resolutions are collected outside React state: re-rendering the trigger while a
// promise is pending would otherwise re-run effects and mask the real assertion.
const results: boolean[] = []

function renderWithProvider(ui: React.ReactElement) {
  return render(<ConfirmProvider>{ui}</ConfirmProvider>)
}

describe('ConfirmDialog', () => {
  beforeEach(() => {
    results.length = 0
    document.body.style.overflow = ''
  })

  afterEach(() => {
    document.body.style.overflow = ''
  })

  it('renders nothing until a confirmation is requested', () => {
    renderWithProvider(<Trigger />)
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
  })

  it('names the object at risk in the accessible name', async () => {
    renderWithProvider(<Trigger />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))

    // jsdom derives the name from aria-labelledby, which points at the title only -
    // so the object has to be in the title, not just in the body.
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveAccessibleName('Delete the bot Aria')
    expect(dialog).toHaveAccessibleDescription('Aria will lose its endpoint and stop replying.')
  })

  it('puts focus on Cancel, so Enter can never run the destructive action', async () => {
    renderWithProvider(<Trigger />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))

    await screen.findByRole('alertdialog')
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Cancel' }))
  })

  it('closes with the dialog removed when Cancel is clicked', async () => {
    renderWithProvider(<Trigger />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([false])
  })

  it('cancels on Escape', async () => {
    renderWithProvider(<Trigger />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    const dialog = await screen.findByRole('alertdialog')

    fireEvent.keyDown(dialog, { key: 'Escape' })

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([false])
  })

  it('runs the action and resolves true when Confirm is clicked', async () => {
    const action = vi.fn()
    renderWithProvider(<Trigger options={{ action, confirmLabel: 'Delete bot' }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Delete bot' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(action).toHaveBeenCalledOnce()
    expect(results).toEqual([true])
  })

  it('lists the consequences that do not fit the message', async () => {
    renderWithProvider(<Trigger options={{ details: ['2 rooms stop replying.'] }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))

    expect(await screen.findByText('2 rooms stop replying.')).toBeInTheDocument()
  })

  it('stays open with both buttons disabled while a slow action is in flight', async () => {
    let finish = () => {}
    const action = () => new Promise<void>((resolve) => (finish = resolve))
    renderWithProvider(<Trigger options={{ action, confirmLabel: 'Delete' }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))

    const confirmButton = await screen.findByRole('button', { name: 'Delete…' })
    expect(confirmButton).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('button', { name: 'Cancel' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.queryByRole('alertdialog')).toBeInTheDocument()

    // A second click while pending must not delete twice.
    fireEvent.click(confirmButton)
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    fireEvent.keyDown(screen.getByRole('alertdialog'), { key: 'Escape' })
    expect(screen.queryByRole('alertdialog')).toBeInTheDocument()

    await act(async () => {
      finish()
    })
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([true])
  })

  it('keeps the dialog open when the action fails, so nothing is silently lost', async () => {
    const action = vi.fn(() => Promise.reject(new Error('offline')))
    renderWithProvider(<Trigger options={{ action }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))

    await waitFor(() => expect(action).toHaveBeenCalledOnce())
    expect(screen.queryByRole('alertdialog')).toBeInTheDocument()
    // Re-armed: the user can retry or back out.
    expect(screen.getByRole('button', { name: 'Delete' })).not.toHaveAttribute('aria-disabled')
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    })
    expect(results).toEqual([false])
  })

  it('returns focus to the button that opened it', async () => {
    renderWithProvider(<Trigger />)
    const trigger = screen.getByRole('button', { name: 'delete' })
    trigger.focus()
    fireEvent.click(trigger)
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(document.activeElement).toBe(trigger)
  })

  it('unlocks page scrolling once the last dialog is answered', async () => {
    renderWithProvider(<Trigger />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')
    expect(document.body.style.overflow).toBe('hidden')

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(document.body.style.overflow).toBe('')
  })

  it('falls back to window.confirm when no provider is mounted', async () => {
    const spy = vi.spyOn(window, 'confirm').mockReturnValue(true)
    render(<Trigger />)

    fireEvent.click(screen.getByRole('button', { name: 'delete' }))

    expect(spy).toHaveBeenCalledWith(
      'Delete the bot Aria\n\nAria will lose its endpoint and stop replying.',
    )
    await waitFor(() => expect(results).toEqual([true]))
    spy.mockRestore()
  })
})
