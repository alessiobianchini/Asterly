import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { ConfirmProvider } from './ConfirmDialog'
import { useConfirm, type ConfirmOptions } from './useConfirm'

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

/**
 * The dimmed layer of a given dialog. The portal renders [backdrop, panel] as
 * siblings in document.body, so the panel's previous element is its own backdrop -
 * the only way to click the lower layer while another dialog is stacked on top.
 */
function backdropOf(dialog: Element) {
  const backdrop = dialog.previousElementSibling
  expect(backdrop).toBeInstanceOf(HTMLElement)
  expect(backdrop).toHaveAttribute('aria-hidden', 'true')
  return backdrop as HTMLElement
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

  it('locks the confirm button while a slow action is in flight, but still lets the user leave', async () => {
    let finish = () => {}
    const action = vi.fn(() => new Promise<void>((resolve) => (finish = resolve)))
    renderWithProvider(<Trigger options={{ action, confirmLabel: 'Delete' }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))

    const confirmButton = await screen.findByRole('button', { name: 'Delete…' })
    expect(confirmButton).toHaveAttribute('aria-disabled', 'true')
    expect(confirmButton).toHaveClass('bg-slate-400')
    // Cancel is the way out of this state, so it must not be announced as disabled, and
    // it no longer cancels: while the request runs the default label says Close.
    const cancelButton = screen.getByRole('button', { name: 'Close' })
    expect(cancelButton).not.toHaveAttribute('aria-disabled')
    expect(screen.getByRole('alertdialog')).toHaveAttribute('aria-busy', 'true')
    // The state is announced in words, not only by a glyph the user cannot rely on.
    expect(screen.getByRole('status')).toHaveTextContent("closing this won't stop the request")
    expect(screen.queryByRole('alertdialog')).toBeInTheDocument()

    // A second click while pending must not delete twice.
    fireEvent.click(confirmButton)
    expect(screen.queryByRole('alertdialog')).toBeInTheDocument()

    await act(async () => {
      finish()
    })
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(action).toHaveBeenCalledOnce()
    expect(results).toEqual([true])
  })

  it('resolves true when Escape dismisses a dialog whose action is still running', async () => {
    // A fetch with no client timeout must never leave a modal the user cannot exit.
    const action = () => new Promise<void>(() => {})
    renderWithProvider(<Trigger options={{ action, confirmLabel: 'Delete' }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('button', { name: 'Delete…' })

    fireEvent.keyDown(dialog, { key: 'Escape' })

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([true])
    // Scroll lock is released even though the promise the dialog waits on never settles.
    expect(document.body.style.overflow).toBe('')
  })

  it('resolves true when Cancel dismisses a dialog whose action is still running', async () => {
    const action = () => new Promise<void>(() => {})
    renderWithProvider(<Trigger options={{ action, confirmLabel: 'Delete' }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('button', { name: 'Delete…' })

    fireEvent.click(screen.getByRole('button', { name: 'Close' }))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([true])
    // The announcement is tied to the pending state, so it leaves with the dialog.
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('keeps a custom cancel label while the action runs', async () => {
    // A site that named the way out ("Keep bot") must not have its wording rewritten.
    const action = () => new Promise<void>(() => {})
    renderWithProvider(
      <Trigger options={{ action, confirmLabel: 'Delete', cancelLabel: 'Keep bot' }} />,
    )
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('button', { name: 'Delete…' })

    const keepBot = screen.getByRole('button', { name: 'Keep bot' })
    expect(keepBot).not.toHaveAttribute('aria-disabled')
    fireEvent.click(keepBot)

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([true])
  })

  it('keeps the dialog open when the action fails, so nothing is silently lost', async () => {
    const action = vi.fn(() => Promise.reject(new Error('offline')))
    renderWithProvider(<Trigger options={{ action }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))

    // The reason is shown, not folded into a false return.
    expect(await screen.findByRole('alert')).toHaveTextContent('offline')
    expect(screen.queryByRole('alertdialog')).toBeInTheDocument()
    // Re-armed: the user can retry or back out.
    expect(screen.getByRole('button', { name: 'Delete' })).not.toHaveAttribute('aria-disabled')
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    })
    expect(results).toEqual([false])
  })

  it('clears the failure from a previous attempt when the action is retried', async () => {
    let attempt = 0
    const action = vi.fn(async () => {
      attempt += 1
      if (attempt === 1) throw new Error('offline')
    })
    renderWithProvider(<Trigger options={{ action }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('alert')

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([true])
  })

  it('resolves true when the provider unmounts while the action is in flight', async () => {
    // A route change, an error-boundary remount or a hot reload can tear the whole
    // provider down mid-request. That is the same user state as dismissing the dialog,
    // so it must give the same answer: the request is already in flight and cannot be
    // recalled, and a false here tells the caller the user said no when they said yes.
    const action = () => new Promise<void>(() => {})
    const { rerender } = render(
      <ConfirmProvider>
        <Trigger options={{ action, confirmLabel: 'Delete' }} />
      </ConfirmProvider>,
    )
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('button', { name: 'Delete…' })

    rerender(<></>)

    await waitFor(() => expect(results).toEqual([true]))
  })

  it('settles an open dialog as false when the provider unmounts before any action', async () => {
    // Nothing was confirmed, so teardown must not read as consent.
    const { rerender } = render(<ConfirmProvider><Trigger /></ConfirmProvider>)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')

    rerender(<></>)

    await waitFor(() => expect(results).toEqual([false]))
  })

  it('reports an action that fails after the dialog was dismissed', async () => {
    // After dismissal the view is gone, so its role="alert" cannot show anything.
    // Swallowing the rejection here would lose the only signal that data is inconsistent.
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {})
    let rejectAction: (error: Error) => void = () => {}
    const action = () => new Promise<void>((_, reject) => (rejectAction = reject))
    renderWithProvider(<Trigger options={{ action, confirmLabel: 'Delete' }} />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    await screen.findByRole('alertdialog')
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('button', { name: 'Delete…' })

    // Escape rather than a Cancel click: the button's pending label is owned by #712.
    fireEvent.keyDown(screen.getByRole('alertdialog'), { key: 'Escape' })
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([true])

    await act(async () => {
      rejectAction(new Error('offline'))
    })

    expect(spy).toHaveBeenCalledWith(
      expect.stringContaining('offline'),
      expect.anything(),
    )
    spy.mockRestore()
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

  it('closes the top confirm when its backdrop is clicked', async () => {
    // Guards the fix from disabling the backdrop entirely: the layer that owns the
    // screen must still answer to a click outside the panel.
    renderWithProvider(<Trigger />)
    fireEvent.click(screen.getByRole('button', { name: 'delete' }))
    const dialog = await screen.findByRole('alertdialog')

    fireEvent.click(backdropOf(dialog))

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([false])
  })

  it('ignores a backdrop click on a confirm that another dialog stacked over', async () => {
    renderWithProvider(
      <>
        <Trigger options={{ title: 'Lower confirm' }} />
        <Trigger options={{ title: 'Upper confirm' }} />
      </>,
    )
    const triggers = screen.getAllByRole('button', { name: 'delete' })
    fireEvent.click(triggers[0])
    const lower = await screen.findByRole('alertdialog', { name: 'Lower confirm' })
    fireEvent.click(triggers[1])
    const upper = await screen.findByRole('alertdialog', { name: 'Upper confirm' })

    // The stack is [lower, upper]. Escape already respects it (`isTopDialogLayer`);
    // a pointer must not be able to reach through the top layer and settle the lower one.
    fireEvent.click(backdropOf(lower))
    expect(lower).toBeInTheDocument()
    expect(upper).toBeInTheDocument()
    expect(results).toEqual([])

    // The top layer still closes on its own backdrop, revealing the lower one.
    fireEvent.click(backdropOf(upper))
    await waitFor(() => expect(screen.queryByRole('alertdialog', { name: 'Upper confirm' })).not.toBeInTheDocument())
    expect(screen.getByRole('alertdialog', { name: 'Lower confirm' })).toBeInTheDocument()
    expect(results).toEqual([false])
  })

  it('never reads a lower-layer backdrop misclick as consent while an action runs', async () => {
    // The dangerous combination: dismissing a pending dialog resolves true (#708),
    // so an unguarded backdrop could confirm a deletion the user never answered.
    const action = () => new Promise<void>(() => {})
    renderWithProvider(
      <>
        <Trigger options={{ title: 'Lower confirm', action, confirmLabel: 'Delete' }} />
        <Trigger options={{ title: 'Upper confirm' }} />
      </>,
    )
    const triggers = screen.getAllByRole('button', { name: 'delete' })
    fireEvent.click(triggers[0])
    const lower = await screen.findByRole('alertdialog', { name: 'Lower confirm' })
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await screen.findByRole('button', { name: 'Delete…' })
    fireEvent.click(triggers[1])
    const upper = await screen.findByRole('alertdialog', { name: 'Upper confirm' })
    expect(upper).toBeInTheDocument()

    fireEvent.click(backdropOf(lower))

    expect(screen.getByRole('alertdialog', { name: 'Lower confirm' })).toBeInTheDocument()
    expect(results).toEqual([])

    // Settle both so the unmount teardown has nothing pending to resolve: the upper
    // layer closes as "cancelled", then the lower one — now on top — closes while
    // its action is still in flight, which resolves true by the pending rule.
    fireEvent.click(backdropOf(upper))
    await waitFor(() => expect(results).toEqual([false]))
    fireEvent.click(backdropOf(screen.getByRole('alertdialog', { name: 'Lower confirm' })))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(results).toEqual([false, true])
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
