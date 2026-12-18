import { useLayoutEffect, useRef } from 'react'
import {
  FOCUSABLE_SELECTOR,
  isTopDialogLayer,
  popDialogLayer,
  pushDialogLayer,
} from './ui/SlideOver/dialogLayers'

const SHORTCUTS: ReadonlyArray<readonly [keys: string, action: string]> = [
  ['Enter', 'Send the message'],
  ['Shift + Enter', 'New line'],
  ['Ctrl + Enter', 'Queue the message for later'],
  ['Ctrl + Shift + T', 'Turn Turbo Mode on or off'],
  ['Ctrl + P', 'Quick open a wiki page (Wiki)'],
  ['Esc', 'Close the mention list'],
  ['Arrow keys, Home, End', 'Move between Settings sections'],
  ['?', 'Show this list'],
]

/** Lists every global and composer shortcut (issue 419). Escape closes it and focus returns to where it was. */
export function KeyboardShortcutsDialog({ onClose }: { onClose: () => void }) {
  const panelRef = useRef<HTMLDivElement>(null)
  const closeRef = useRef<HTMLButtonElement | null>(null)
  // The caller passes an inline handler; reading it through a ref keeps the effect
  // that owns the layer stack from tearing down and re-focusing on every render.
  const onCloseRef = useRef(onClose)

  useLayoutEffect(() => {
    onCloseRef.current = onClose
  }, [onClose])

  // Layout effect, not a passive one: a test (or a user pressing Escape right away)
  // can act on the dialog in the same commit, and a stack that is only pushed later
  // lets the panel underneath answer the keystroke first.
  useLayoutEffect(() => {
    const panel = panelRef.current
    if (!panel) return

    const previous =
      document.activeElement instanceof HTMLElement ? document.activeElement : null
    // Joins the stack shared with SlideOver and the confirm dialog, so this layer -
    // not the editor behind it - owns Escape and Tab, and the scroll lock is ref-counted.
    pushDialogLayer(panel)

    const visibleFocusables = () =>
      Array.from(panel.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter(
        (el) => el.offsetParent !== null,
      )

    closeRef.current?.focus()

    const handleKeyDown = (event: KeyboardEvent) => {
      if (!isTopDialogLayer(panel)) return

      if (event.key === 'Escape') {
        event.preventDefault()
        onCloseRef.current()
        return
      }

      if (event.key !== 'Tab') return

      const focusable = visibleFocusables()
      if (focusable.length === 0) return

      const first = focusable[0]
      const last = focusable[focusable.length - 1]

      if (event.shiftKey) {
        if (document.activeElement === first || !panel.contains(document.activeElement)) {
          event.preventDefault()
          last.focus()
        }
      } else if (document.activeElement === last || !panel.contains(document.activeElement)) {
        event.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', handleKeyDown)

    return () => {
      document.removeEventListener('keydown', handleKeyDown)
      popDialogLayer(panel)
      previous?.focus()
    }
  }, [])

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/40 p-4">
      <div
        ref={panelRef}
        role="dialog"
        aria-modal="true"
        aria-labelledby="keyboard-shortcuts-title"
        className="w-full max-w-md rounded-xl border border-slate-200 bg-white p-4 shadow-lg"
      >
        <div className="flex items-center justify-between gap-2">
          <h2 id="keyboard-shortcuts-title" className="text-base font-semibold text-slate-900">Keyboard shortcuts</h2>
          <button
            ref={closeRef}
            type="button"
            onClick={onClose}
            className="rounded border border-slate-300 px-2 py-0.5 text-sm text-slate-700 hover:bg-slate-100 focus-visible:outline-2 focus-visible:outline-indigo-600"
          >
            Close
          </button>
        </div>
        <dl className="mt-3 grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-sm">
          {SHORTCUTS.map(([keys, action]) => (
            <div key={keys} className="contents">
              <dt><kbd className="rounded bg-slate-100 px-1.5 py-0.5 font-mono text-xs text-slate-800">{keys}</kbd></dt>
              <dd className="text-slate-700">{action}</dd>
            </div>
          ))}
        </dl>
      </div>
    </div>
  )
}
