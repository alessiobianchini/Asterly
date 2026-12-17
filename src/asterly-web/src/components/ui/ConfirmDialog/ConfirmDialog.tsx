import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useId,
  useRef,
  useState,
  type RefObject,
} from 'react'
import { createPortal } from 'react-dom'
import {
  FOCUSABLE_SELECTOR,
  isTopDialogLayer,
  popDialogLayer,
  pushDialogLayer,
} from '../SlideOver/SlideOver'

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

type ConfirmFn = (options: ConfirmOptions) => Promise<boolean>

// No `aria-disabled:opacity-60`: at 60% opacity white on the tone colours falls to
// ~2.7:1, below WCAG AA. The locked state is painted with a solid token instead.
const CONFIRM_BUTTON =
  'inline-flex items-center gap-1.5 rounded-lg px-4 py-2 text-sm font-medium text-white ' +
  'focus:outline-none focus:ring-2 focus:ring-indigo-500 focus:ring-offset-2'

const CANCEL_BUTTON =
  'rounded-lg border border-slate-200 px-4 py-2 text-sm font-medium text-slate-700 ' +
  'hover:bg-slate-50 focus:outline-none focus:ring-2 ' +
  'focus:ring-indigo-500 focus:ring-offset-2'

const ConfirmContext = createContext<ConfirmFn | null>(null)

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

interface Entry extends ConfirmOptions {
  id: number
  /** Idempotent: safe to call from both the normal settle path and the teardown net. */
  resolve: (confirmed: boolean) => void
  // Owned by the view but readable from the provider's teardown, so both paths use the
  // same pending-aware rule instead of inventing opposite answers for one user state.
  settledRef: RefObject<boolean>
  pendingRef: RefObject<boolean>
}

let nextEntryId = 1

export interface ConfirmProviderProps {
  children: React.ReactNode
}

/** Mount once, high in the tree (App), so every page and tab can call `useConfirm`. */
export function ConfirmProvider({ children }: ConfirmProviderProps) {
  const [entries, setEntries] = useState<Entry[]>([])

  const confirm = useCallback<ConfirmFn>((options) => {
    return new Promise<boolean>((resolve) => {
      // Guarded here rather than in each caller: during a teardown the view's `cancel`
      // may have marked the entry settled while the state update that would have
      // resolved it was dropped, so a second attempt must be possible but never change
      // an answer already given.
      let answered = false
      setEntries((prev) => [
        ...prev,
        {
          ...options,
          id: nextEntryId++,
          resolve: (confirmed: boolean) => {
            if (answered) return
            answered = true
            resolve(confirmed)
          },
          settledRef: { current: false },
          pendingRef: { current: false },
        },
      ])
    })
  }, [])

  // Removing an entry without resolving would leave its promise pending forever, so the
  // provider's teardown settles whatever is still on screen (see the rule below).
  const entriesRef = useRef<Entry[]>([])
  useEffect(() => {
    entriesRef.current = entries
  }, [entries])
  // Teardown uses the same pending-aware rule as `cancel`: a request already in flight
  // cannot be recalled, so it settles true exactly as dismissing the dialog does. Nothing
  // started means nothing was confirmed, so it settles false. One user state, one answer.
  // Unconditional because `resolve` is idempotent: anything the normal path already
  // answered is a no-op here, anything whose settle was dropped mid-teardown is not.
  // Marking the entry settled stops the view's still-running action from writing state
  // to a component React has already torn down.
  useEffect(() => {
    const current = entriesRef
    return () => {
      for (const entry of current.current) {
        entry.settledRef.current = true
        entry.resolve(entry.pendingRef.current)
      }
    }
  }, [])

  const remove = useCallback((id: number, confirmed: boolean) => {
    setEntries((prev) => {
      const entry = prev.find((item) => item.id === id)
      if (!entry) return prev
      entry.resolve(confirmed)
      return prev.filter((item) => item.id !== id)
    })
  }, [])

  return (
    <ConfirmContext.Provider value={confirm}>
      {children}
      {entries.map((entry) => (
        <ConfirmDialogView key={entry.id} entry={entry} onSettle={remove} />
      ))}
    </ConfirmContext.Provider>
  )
}

interface ConfirmDialogViewProps {
  entry: Entry
  /** Stable across renders: an inline arrow here would re-run the layer effect. */
  onSettle: (id: number, confirmed: boolean) => void
}

function ConfirmDialogView({ entry, onSettle }: ConfirmDialogViewProps) {
  const panelRef = useRef<HTMLDivElement>(null)
  const cancelRef = useRef<HTMLButtonElement>(null)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<string | null>(null)
  // Owned by the handlers below, never written during render: `confirmNow` sets it
  // before awaiting, so a second click in the same tick is already blocked.
  // Aliased from the entry, not local refs: the provider's teardown reads the same
  // flags to settle with the same pending-aware rule this view uses on dismissal.
  const pendingRef = entry.pendingRef
  const settledRef = entry.settledRef
  const titleId = useId()
  const descriptionId = useId()
  const confirmLabel = entry.confirmLabel ?? 'Delete'
  // While the request is in flight the button no longer cancels anything - it closes
  // a dialog whose action is already running. Only the default label is renamed, so a
  // site that passed its own `cancelLabel` keeps saying what it means.
  const cancelLabel = entry.cancelLabel ?? (pending ? 'Close' : 'Cancel')
  const destructive = (entry.tone ?? 'danger') === 'danger'

  // Cancel is the only way out that does not run `action`, so it needs the guard.
  // Reading `pending` from a ref keeps this callback stable: a new identity would
  // tear down and re-push the dialog layer on every state change.
  const cancel = useCallback(() => {
    if (settledRef.current) return
    // Dismissing while the request is in flight resolves true rather than trapping
    // the user: they already said yes, the call cannot be recalled from here (these
    // call sites pass no AbortSignal), and a modal that waits forever on a hung fetch
    // is worse than one that closes early. A failed action is different - see below.
    settledRef.current = true
    onSettle(entry.id, pendingRef.current)
  }, [onSettle, entry.id])

  useEffect(() => {
    const panel = panelRef.current
    if (!panel) return
    // A plain HTMLElement binding: the null guard above does not carry into the
    // keydown closure, and the shared layer helpers take a non-null element.
    const node: HTMLElement = panel
    const trigger = document.activeElement as HTMLElement | null
    pushDialogLayer(node)
    // Focus starts on Cancel: Enter must never run the destructive action.
    cancelRef.current?.focus()

    function handleKeyDown(event: KeyboardEvent) {
      // A dialog stacked above this one owns the keyboard; a confirm opened over a
      // form panel must not close both layers with a single Escape.
      if (!isTopDialogLayer(node)) return
      if (event.key === 'Escape') {
        event.preventDefault()
        cancel()
        return
      }
      if (event.key !== 'Tab') return
      const focusable = Array.from(node.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter(
        (element) => element.offsetParent !== null,
      )
      if (focusable.length === 0) return
      const first = focusable[0]
      const last = focusable[focusable.length - 1]
      const outside = !node.contains(document.activeElement)
      if (event.shiftKey && (document.activeElement === first || outside)) {
        event.preventDefault()
        last.focus()
      } else if (!event.shiftKey && (document.activeElement === last || outside)) {
        event.preventDefault()
        first.focus()
      }
    }
    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('keydown', handleKeyDown)
      popDialogLayer(panel)
      // Return focus where the user pressed the button, so a keyboard user is not
      // dropped at the top of the document after answering.
      if (trigger && trigger.isConnected) trigger.focus()
    }
  }, [cancel])

  // The dialog stays mounted while `action` runs. Only the confirm button is locked,
  // which is what makes a second click, or a second Enter, a no-op instead of a second
  // deletion; Cancel stays actionable because it is the way out of a hung request.
  async function confirmNow() {
    if (settledRef.current || pendingRef.current) return
    if (entry.action) {
      pendingRef.current = true
      setPending(true)
      setError(null)
      try {
        await entry.action()
      } catch (err: unknown) {
        // A failing action is not "the user said no". Keep the consequences on screen,
        // name what went wrong, and re-arm both buttons so the user can retry or back out.
        pendingRef.current = false
        const message = err instanceof Error ? err.message : 'Something went wrong. Nothing was changed.'
        if (settledRef.current) {
          // The dialog closed while the request was in flight, so there is no role="alert"
          // left to show this in. Console-only is the app's existing failure channel
          // (ErrorBoundary.tsx logs the same way) - losing it would hide an inconsistency
          // between what the user deleted and what the server actually did.
          console.error(`Confirm action failed after its dialog closed: ${message}`, err)
          return
        }
        setPending(false)
        setError(message)
        return
      }
    }
    settledRef.current = true
    onSettle(entry.id, true)
  }

  // The pointer has to respect the layer stack exactly like `handleKeyDown` does:
  // with a SlideOver or a second confirm on top of this one, a click that reaches
  // this backdrop settles the wrong dialog. That is worse than a stray close,
  // because `cancel()` resolves true while an action is pending - a misclick would
  // read as consent for a confirmation the user was not answering.
  function handleBackdropClick() {
    const node = panelRef.current
    if (!node || !isTopDialogLayer(node)) return
    cancel()
  }

  return createPortal(
    <>
      <div className="fixed inset-0 z-50 bg-slate-900/40" aria-hidden="true" onClick={handleBackdropClick} />
      <div
        ref={panelRef}
        role="alertdialog"
        aria-modal="true"
        aria-busy={pending || undefined}
        aria-labelledby={titleId}
        aria-describedby={descriptionId}
        tabIndex={-1}
        className="fixed inset-x-0 top-1/4 z-50 mx-auto w-full max-w-md rounded-xl bg-white px-5 py-4 shadow-xl"
      >
        <h2 id={titleId} className="text-base font-semibold text-slate-900">
          {entry.title}
        </h2>
        <p id={descriptionId} className="mt-1.5 text-sm text-slate-600">
          {entry.message}
        </p>
        {entry.details && entry.details.length > 0 && (
          <ul className="mt-2 list-disc space-y-0.5 pl-5 text-sm text-slate-500">
            {/* Indexed: two details with the same text (e.g. two pages sharing a title) are still two rows. */}
            {entry.details.map((detail, index) => (
              <li key={`${detail}-${index}`}>{detail}</li>
            ))}
          </ul>
        )}
        {error && (
          <p role="alert" className="mt-2 text-sm text-red-600">
            {error}
          </p>
        )}
        {/* Polite, and a separate region from the error above, so an announcement that
            closing will not stop the request can never swallow a failure. */}
        {pending && !error && (
          <p role="status" className="mt-2 text-sm text-slate-500">
            Working… closing this won&apos;t stop the request.
          </p>
        )}
        <div className="mt-4 flex justify-end gap-2">
          <button
            ref={cancelRef}
            type="button"
            onClick={cancel}
            className={CANCEL_BUTTON}
          >
            {cancelLabel}
          </button>
          <button
            type="button"
            aria-disabled={pending || undefined}
            onClick={() => {
              void confirmNow()
            }}
            className={
              CONFIRM_BUTTON +
              // While locked, a solid slate instead of an opacity fade: white at 60%
              // opacity on red/indigo is ~2.7:1, white on bg-slate-400 is ~7.5:1 (AA).
              (pending
                ? ' bg-slate-400'
                : destructive
                  ? ' bg-red-600 hover:bg-red-700'
                  : ' bg-indigo-600 hover:bg-indigo-700')
            }
          >
            {pending ? `${confirmLabel}…` : confirmLabel}
          </button>
        </div>
      </div>
    </>,
    document.body,
  )
}
