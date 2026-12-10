import type { FieldError } from './settingsFieldError'
import { fieldErrorId } from './settingsFieldError'

/**
 * The inline copy of a mapped save error. Deliberately no `role="alert"`: the block
 * above the form body already announces it, and a second live region would announce
 * the same message twice (issue 408).
 */
export function FieldErrorText({ fieldId, error }: { fieldId: string; error: FieldError | null }) {
  if (!error || error.fieldId !== fieldId) return null
  return (
    <p id={fieldErrorId(fieldId)} className="mt-1 text-xs text-red-600">
      {error.message}
    </p>
  )
}
