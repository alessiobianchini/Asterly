import { createContext, useCallback, useContext } from 'react'

export interface ConfirmOptions {
  /** Headline of the dialog, and part of its accessible name. */
  title: string
  /** What the action costs, naming the object the user is about to lose. */
  message: string
  /** Consequences that do not fit in one sentence, e.g. the bots left without an endpoint. */
  details?: string[]
  confirmLabel?: string
  cancelLabel?: string
  /** Danger is the default: the primitive exists for destructive actions. */
  tone?: 'danger' | 'primary'
  /**
   * Runs when the user confirms. The dialog stays open with Confirm locked while it
   * runs, so a double click cannot act twice. Resolving closes the dialog and fulfils
   * `confirm()` with true; rejecting keeps the dialog open, shows the error with
   * role="alert" and re-arms both buttons - it never folds the failure into a false
   * return. Escape, the backdrop and Cancel dismiss the dialog even while `action` is
   * still running: the request is already in flight and cannot be recalled here, so
   * closing resolves true. That is what keeps a hung fetch from locking the UI.
   *
   * `confirm()` resolving true means "the user confirmed", never "the action
   * succeeded" - it can return true for a request that later fails, and it returns
   * false only when the user backed out before anything was sent. Treat the return
   * value as consent; get the outcome from `action` itself.
   *
   * Because `action` runs at answer time, it must not read render-time collections:
   * the closure captures the array from the render that opened the dialog, and a
   * refresh in between makes an absolute write-back resurrect deleted rows and drop
   * added ones. Resolve against a latest-value ref (or recompute inside `action`).
   */
  action?: () => void | Promise<void>
}

export type ConfirmFn = (options: ConfirmOptions) => Promise<boolean>

/**
 * The channel between `useConfirm` and a mounted `ConfirmProvider`. It lives beside the
 * hook rather than in the component file so each module exports one kind of thing, which
 * is what keeps React Fast Refresh working on the dialog itself.
 */
export const ConfirmContext = createContext<ConfirmFn | null>(null)

/**
 * A promise-based replacement for `window.confirm`:
 * `const ok = await confirm({ title, message, action })`.
 *
 * The native dialog cannot be styled, cannot list what is at stake, and puts the
 * riskiest button under Enter. Here focus starts on Cancel, so both Enter and
 * Escape are the safe answer.
 *
 * Without a mounted `ConfirmProvider` it falls back to `window.confirm` instead of
 * throwing: a leaf component tested on its own then keeps the old behaviour rather
 * than showing a blank screen.
 */
export function useConfirm(): ConfirmFn {
  const confirmFromContext = useContext(ConfirmContext)
  const fallback = useCallback<ConfirmFn>(async (options) => {
    // The native dialog has no slots, so everything the component would have rendered is flattened here: a
    // component tested or mounted without a provider must still name the same consequences, not just the headline.
    const details = options.details?.length ? `\n\n${options.details.map((line) => `• ${line}`).join('\n')}` : ''
    if (!window.confirm(`${options.title}\n\n${options.message}${details}`)) return false
    // Mirrors ConfirmDialogView in what it does, not in how it reports: the action runs
    // only after a yes, and a throwing action resolves false because the native dialog
    // has no slot for an error message. Every migrated site catches inside `action` and
    // renders its own banner, so the failure still reaches the user; a new caller that
    // does not must mount the provider instead of relying on this path.
    try {
      await options.action?.()
    } catch {
      return false
    }
    return true
  }, [])
  return confirmFromContext ?? fallback
}
