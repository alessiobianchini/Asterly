import { useCallback, useState } from 'react'

export interface DiscardGuard {
  /** True while the draft differs from what the form was opened with. */
  isDirty: boolean
  /** True when a close was refused because the draft is dirty. */
  confirmDiscard: boolean
  /** Close entry point for Escape, the X button and Cancel. */
  requestClose: () => void
  keepEditing: () => void
  /** Close without asking (used by the explicit discard button). */
  discard: () => void
}

export interface DiscardGuardOptions {
  open: boolean
  /** Identifies the record being edited; changing it re-baselines the draft. */
  formKey: string
  /** `serializeForm(draft)` of the current form state. */
  dirtyValue: string
  onClose: () => void
}

/**
 * Unsaved-changes guard for a Settings editor: a close request is refused while
 * the draft differs from the values it was opened with.
 */
export function useDiscardGuard({
  open,
  formKey,
  dirtyValue,
  onClose,
}: DiscardGuardOptions): DiscardGuard {
  const identity = `${open ? 'open' : 'closed'}:${formKey}`
  const [snapshot, setSnapshot] = useState({
    identity,
    baseline: dirtyValue,
    confirming: false,
  })

  // Documented render-phase adjustment: re-baseline when the form is opened or
  // points at another record, so opening never shows a stale dirty state.
  if (snapshot.identity !== identity) {
    setSnapshot({ identity, baseline: dirtyValue, confirming: false })
  }

  const isDirty = dirtyValue !== snapshot.baseline
  const confirming = snapshot.confirming

  const keepEditing = useCallback(() => {
    setSnapshot((prev) => ({ ...prev, confirming: false }))
  }, [])

  const requestClose = useCallback(() => {
    if (!isDirty) {
      onClose()
      return
    }
    // While the prompt is already up, a second Escape backs out of it instead of
    // repeating a no-op; closing from the keyboard then goes through Discard.
    if (confirming) {
      keepEditing()
      return
    }
    setSnapshot((prev) => ({ ...prev, confirming: true }))
  }, [isDirty, confirming, onClose, keepEditing])

  return {
    isDirty,
    confirmDiscard: confirming && isDirty,
    requestClose,
    keepEditing,
    discard: onClose,
  }
}
