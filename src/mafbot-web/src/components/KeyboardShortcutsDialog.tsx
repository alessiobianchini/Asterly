import { useEffect, useRef } from 'react'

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
  const closeRef = useRef<HTMLButtonElement | null>(null)

  useEffect(() => {
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null
    closeRef.current?.focus()
    return () => previous?.focus()
  }, [])

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/40 p-4">
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="keyboard-shortcuts-title"
        onKeyDown={(event) => {
          if (event.key === 'Escape') {
            event.stopPropagation()
            onClose()
          }
        }}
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
