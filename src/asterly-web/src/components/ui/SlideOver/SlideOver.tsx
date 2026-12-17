import { Fragment, useId, useLayoutEffect, useRef } from "react"
import { createPortal } from "react-dom"
import { X } from "lucide-react"

export interface SlideOverProps {
  isOpen: boolean
  onClose: () => void
  title: string
  description?: string
  children: React.ReactNode
  size?: "sm" | "md" | "lg" | "xl" | "full"
  showCloseButton?: boolean
  closeOnBackdropClick?: boolean
  className?: string
  headerClassName?: string
  contentClassName?: string
}

export const FOCUSABLE_SELECTOR = [
  "button:not(:disabled)",
  "[href]",
  "input:not(:disabled)",
  "select:not(:disabled)",
  "textarea:not(:disabled)",
  '[tabindex]:not([tabindex="-1"]):not(:disabled)',
].join(",")

// Only the dialog that owns focus reacts to keyboard events: without this, one
// Escape would close every dialog stacked on top of each other.
const panelStack: HTMLElement[] = []

// Nested dialogs share document.body: unstacking must not unlock page scrolling
// while a dialog underneath is still open.
let scrollLockCount = 0

function isTopmost(panel: HTMLElement) {
  return panelStack[panelStack.length - 1] === panel
}

// Dialogs that are not SlideOvers (the confirm dialog, for example) still have to
// join the same stack: a confirmation opened on top of a form panel is the layer
// that owns the keyboard, and one Escape must close only it.
export function pushDialogLayer(panel: HTMLElement) {
  panelStack.push(panel)
  scrollLockCount += 1
  document.body.style.overflow = 'hidden'
}

export function popDialogLayer(panel: HTMLElement) {
  const index = panelStack.indexOf(panel)
  if (index >= 0) panelStack.splice(index, 1)
  scrollLockCount = Math.max(0, scrollLockCount - 1)
  if (scrollLockCount === 0) {
    document.body.style.overflow = ''
  }
}

export function isTopDialogLayer(panel: HTMLElement) {
  return isTopmost(panel)
}

export function SlideOver({
  isOpen,
  onClose,
  title,
  description,
  children,
  size = "lg",
  showCloseButton = true,
  closeOnBackdropClick = true,
  className = "",
  headerClassName = "",
  contentClassName = "",
}: SlideOverProps) {
  const panelRef = useRef<HTMLDivElement>(null)
  const previousActiveElement = useRef<HTMLElement | null>(null)
  const keydownHandlerRef = useRef<((e: KeyboardEvent) => void) | null>(null)
  const focusableElementsRef = useRef<HTMLElement[]>([])
  // Stable per-instance ids: two stacked dialogs must not share aria-labelledby.
  const titleId = useId()
  const descriptionId = useId()
  // The caller's handler is usually an inline function; reading it from a ref keeps
  // the open effect from tearing down and re-focusing on every keystroke.
  const onCloseRef = useRef(onClose)
  // Layout effects, not passive ones: a dialog that mounts on top of this one is
  // visible in the DOM in the same commit, and a test (or a user pressing Escape
  // immediately) can act on it before passive effects run. Reading the stale
  // handler then closes the wrong layer.
  useLayoutEffect(() => {
    onCloseRef.current = onClose
  }, [onClose])

  useLayoutEffect(() => {
    if (!isOpen || !panelRef.current) return

    const panel = panelRef.current
    // Save current focus before opening
    previousActiveElement.current = document.activeElement as HTMLElement
    pushDialogLayer(panel)

    const updateFocusableElements = () => {
      focusableElementsRef.current = Array.from(
        panel.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)
      ).filter((el) => el.offsetParent !== null)
    }

    updateFocusableElements()

    // Prefer the first empty text field so a keyboard user lands where they type;
    // fall back to the panel itself (tabIndex -1) rather than the Close button.
    const firstEditable = focusableElementsRef.current.find(
      (el) =>
        (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) &&
        !el.value &&
        el.type !== 'checkbox' &&
        el.type !== 'radio' &&
        el.type !== 'color',
    )
    ;(firstEditable ?? panel).focus()

    function handleKeyDown(e: KeyboardEvent) {
      if (!isTopmost(panel)) return

      if (e.key === "Escape") {
        e.preventDefault()
        onCloseRef.current()
        return
      }

      if (e.key !== "Tab") return

      updateFocusableElements()
      const focusable = focusableElementsRef.current
      if (focusable.length === 0) return

      const first = focusable[0]
      const last = focusable[focusable.length - 1]

      if (e.shiftKey) {
        if (document.activeElement === first || !panel.contains(document.activeElement)) {
          e.preventDefault()
          last.focus()
        }
      } else {
        if (document.activeElement === last || !panel.contains(document.activeElement)) {
          e.preventDefault()
          first.focus()
        }
      }
    }

    keydownHandlerRef.current = handleKeyDown
    document.addEventListener("keydown", handleKeyDown)

    return () => {
      if (keydownHandlerRef.current) {
        document.removeEventListener("keydown", keydownHandlerRef.current)
        keydownHandlerRef.current = null
      }
      popDialogLayer(panel)
      if (previousActiveElement.current?.focus) {
        previousActiveElement.current.focus()
      }
    }
    // onClose is read through a ref so typing in the form never re-runs this effect.
  }, [isOpen])

  if (!isOpen) return null

  const sizeClasses = {
    sm: "max-w-sm",
    md: "max-w-md",
    lg: "max-w-2xl",
    xl: "max-w-4xl",
    full: "max-w-full",
  }

  const panelContent = (
    <div
      className={
        `
        fixed inset-y-0 right-0 z-50 w-full bg-white shadow-xl
        flex flex-col transition-transform duration-150 ease-out
        ${sizeClasses[size]}
        ${className}
      `.trim()
      }
      ref={panelRef}
      role="dialog"
      aria-modal="true"
      aria-labelledby={title ? titleId : undefined}
      aria-describedby={description ? descriptionId : undefined}
      tabIndex={-1}
    >
      <header className={
        `
        flex items-center justify-between gap-3 border-b border-slate-200 px-4 py-3
        ${headerClassName}
      `.trim()
      }
      >
        <h2 id={titleId} className="text-lg font-semibold text-slate-900">
          {title}
        </h2>
        {description && (
          <p id={descriptionId} className="text-sm text-slate-500 hidden sm:block">
            {description}
          </p>
        )}
        {showCloseButton && (
          <button
            type="button"
            onClick={onClose}
            className="
              inline-flex items-center justify-center rounded-lg p-2 text-slate-500
              hover:bg-slate-100 hover:text-slate-700
              focus:outline-none focus:ring-2 focus:ring-indigo-500 focus:ring-offset-2
              transition-colors
            "
            aria-label="Close"
          >
            <X className="h-5 w-5" />
          </button>
        )}
      </header>

      <div className={
        `
        flex-1 overflow-y-auto p-4
        ${contentClassName}
      `.trim()
      }
      >
        {children}
      </div>
    </div>
  )

  const backdrop = (
    <div
      className={`
        fixed inset-0 z-40 bg-black/50 backdrop-blur-sm
        transition-opacity duration-150
        ${closeOnBackdropClick ? '' : 'lg:hidden'}
      `.trim()}
      onClick={closeOnBackdropClick ? onClose : undefined}
      aria-hidden="true"
    />
  )

  return createPortal(
    <Fragment>
      {backdrop}
      {panelContent}
    </Fragment>,
    document.body
  )
}
