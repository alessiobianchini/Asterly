import { useEffect, useMemo } from 'react'

/**
 * Maps a rejected save to the input that caused it.
 *
 * The dialog body scrolls and the submit button sits at the bottom, so an error
 * rendered only above the body is invisible to the person who triggered it
 * (issue 408). The message keeps its top `role="alert"` copy for announcement and
 * gains a neighbour of the field, so a screen reader lands on it with focus.
 */

export interface FieldErrorRule {
  /** `id` of the input this rule points at. */
  fieldId: string
  /** Tested against the message the server, or the local duplicate check, produced. */
  pattern: RegExp
}

export interface FieldError {
  fieldId: string
  message: string
}

/** Returns the first rule whose pattern matches, or null when nothing is mappable. */
export function findFieldError(message: string, rules: FieldErrorRule[]): FieldError | null {
  for (const rule of rules) {
    if (rule.pattern.test(message)) return { fieldId: rule.fieldId, message }
  }
  return null
}

/**
 * The field a dialog error belongs to, focused when it changes. The error text
 * stays the single source of truth in the tab, so the top alert and the inline
 * copy can never disagree.
 */
export default function useFieldError(error: string | null, rules: FieldErrorRule[]): FieldError | null {
  // `rules` is a module-level constant in every tab, so the object identity below
  // changes only when the message changes: a rerun of the effect means a new error.
  const fieldError = useMemo(
    () => (error === null ? null : findFieldError(error, rules)),
    [error, rules],
  )
  useEffect(() => {
    // Like the discard prompt in SettingsFormDialog (issue 407): a prompt that
    // replaces nothing on screen must not leave focus behind on the submit button.
    if (fieldError) document.getElementById(fieldError.fieldId)?.focus()
  }, [fieldError])
  return fieldError
}

/**
 * Props for the input the error was mapped to; empty while another field owns it.
 * `helpId` is the id of help text the input already points at, so the error adds to
 * the description instead of replacing it (Max Tokens per Run, issue 408).
 */
export function fieldErrorProps(fieldId: string, error: FieldError | null, helpId?: string) {
  if (!error || error.fieldId !== fieldId) {
    return { 'aria-invalid': undefined, 'aria-describedby': helpId }
  }
  return {
    'aria-invalid': true as const,
    'aria-describedby': helpId ? `${helpId} ${fieldErrorId(fieldId)}` : fieldErrorId(fieldId),
  }
}

export function fieldErrorId(fieldId: string): string {
  return `${fieldId}-error`
}
