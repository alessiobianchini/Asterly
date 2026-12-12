import { useEffect, useRef, type ReactNode } from 'react'
import { SlideOver } from '../ui/SlideOver/SlideOver'
import { useDiscardGuard } from './useDiscardGuard'

export interface SettingsFormDialogApi {
  /** Close request honoring the unsaved-changes guard (use it for Cancel). */
  requestClose: () => void
}

export interface SettingsFormDialogProps {
  open: boolean
  /** Dialog heading and accessible name. */
  title: string
  /** Called only when closing is allowed: clean form, or discard confirmed. */
  onClose: () => void
  /** `serializeForm(draft)` of the current form state. */
  dirtyValue: string
  /** Identifies the record being edited; changing it re-baselines the draft. */
  formKey?: string
  /** Lets a nested dialog (e.g. the folder picker) own the close request. */
  suspendClose?: boolean
  /** Validation error from the server; rendered inside the dialog, not behind it. */
  error?: string | null
  size?: 'sm' | 'md' | 'lg' | 'xl' | 'full'
  children: ReactNode | ((api: SettingsFormDialogApi) => ReactNode)
}

/**
 * Editor dialog shared by the Settings tabs: an accessible SlideOver plus an
 * unsaved-changes guard, so a half-filled form cannot vanish on Escape.
 */
export function SettingsFormDialog({
  open,
  title,
  onClose,
  dirtyValue,
  formKey = '',
  suspendClose = false,
  error = null,
  size = 'lg',
  children,
}: SettingsFormDialogProps) {
  const guard = useDiscardGuard({ open, formKey, dirtyValue, onClose })
  const keepEditingRef = useRef<HTMLButtonElement>(null)

  // The prompt replaces nothing on screen, so a keyboard user would otherwise
  // keep focus on a control that no longer performs the action they expect.
  // When the prompt goes away its focused button goes with it: put focus back where the user was (issue 407).
  useEffect(() => {
    if (!guard.confirmDiscard) return
    const previous = document.activeElement as HTMLElement | null
    keepEditingRef.current?.focus()
    return () => {
      if (previous && previous !== document.body && previous.isConnected) previous.focus()
    }
  }, [guard.confirmDiscard])

  // A nested dialog owns the close request while it is open; acting here would
  // drop two layers with one Escape.
  function requestClose() {
    if (suspendClose) return
    guard.requestClose()
  }

  const body = typeof children === 'function' ? children({ requestClose }) : children

  return (
    <SlideOver isOpen={open} onClose={requestClose} title={title} size={size}>
      <div className="space-y-4">
        {guard.confirmDiscard && (
          <div
            role="status"
            aria-label="Unsaved changes"
            className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-amber-200 bg-amber-50 px-3 py-2 text-sm text-amber-900"
          >
            <span>You have unsaved changes. Discard them and close?</span>
            <span className="flex items-center gap-2">
              <button
                type="button"
                onClick={guard.discard}
                className="rounded-lg bg-amber-600 px-2.5 py-1 text-xs font-medium text-white hover:bg-amber-700"
              >
                Discard changes
              </button>
              <button
                type="button"
                ref={keepEditingRef}
                onClick={guard.keepEditing}
                className="rounded-lg border border-amber-300 bg-white px-2.5 py-1 text-xs font-medium text-amber-800 hover:bg-amber-100"
              >
                Keep editing
              </button>
            </span>
          </div>
        )}
        {error && (
          <div
            role="alert"
            className="rounded-lg border border-red-200 bg-red-50 px-3 py-2 text-sm text-red-700"
          >
            {error}
          </div>
        )}
        {body}
      </div>
    </SlideOver>
  )
}
