import { Fragment, useEffect, useRef } from "react"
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

  useEffect(() => {
    if (!isOpen || !panelRef.current) return

    // Save current focus before opening
    previousActiveElement.current = document.activeElement as HTMLElement

    const focusableSelectors = [
      "button:not(:disabled)",
      "[href]",
      "input:not(:disabled)",
      "select:not(:disabled)",
      "textarea:not(:disabled)",
      '[tabindex]:not([tabindex="-1"]):not(:disabled)',
    ].join(",")

    const updateFocusableElements = () => {
      if (!panelRef.current) return
      focusableElementsRef.current = Array.from(
        panelRef.current.querySelectorAll<HTMLElement>(focusableSelectors)
      ).filter((el) => el.offsetParent !== null)
    }

    updateFocusableElements()

    const firstFocusable = focusableElementsRef.current[0]
    if (firstFocusable) {
      firstFocusable.focus()
    } else {
      panelRef.current.focus()
    }

    function handleKeyDown(e: KeyboardEvent) {
      if (e.key === "Escape") {
        e.preventDefault()
        onClose()
        return
      }

      if (e.key !== "Tab") return

      updateFocusableElements()
      const focusable = focusableElementsRef.current
      if (focusable.length === 0) return

      const first = focusable[0]
      const last = focusable[focusable.length - 1]

      if (e.shiftKey) {
        if (document.activeElement === first) {
          e.preventDefault()
          last.focus()
        }
      } else {
        if (document.activeElement === last) {
          e.preventDefault()
          first.focus()
        }
      }
    }

    keydownHandlerRef.current = handleKeyDown
    document.addEventListener("keydown", handleKeyDown)
    document.body.style.overflow = "hidden"

    return () => {
      if (keydownHandlerRef.current) {
        document.removeEventListener("keydown", keydownHandlerRef.current)
        keydownHandlerRef.current = null
      }
      document.body.style.overflow = ""
      if (previousActiveElement.current?.focus) {
        previousActiveElement.current.focus()
      }
    }
  }, [isOpen, onClose])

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
      aria-labelledby={title ? "slideover-title" : undefined}
      aria-describedby={description ? "slideover-description" : undefined}
      tabIndex={-1}
    >
      <header className={
        `
        flex items-center justify-between gap-3 border-b border-slate-200 px-4 py-3
        ${headerClassName}
      `.trim()
      }
      >
        <h2 id="slideover-title" className="text-lg font-semibold text-slate-900">
          {title}
        </h2>
        {description && (
          <p id="slideover-description" className="text-sm text-slate-500 hidden sm:block">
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
      className="
        fixed inset-0 z-40 bg-black/50 backdrop-blur-sm
        transition-opacity duration-150
        lg:hidden
      "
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
