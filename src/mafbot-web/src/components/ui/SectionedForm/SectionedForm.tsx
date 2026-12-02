import {
  createContext,
  use,
  useId,
  useState,
  type ComponentProps,
  type ReactNode,
} from 'react'
import { ChevronDown } from 'lucide-react'

interface SectionedFormContextValue {
  isSubmitting: boolean
  disabled: boolean
}

const SectionedFormContext = createContext<SectionedFormContextValue>({
  isSubmitting: false,
  disabled: false,
})

const FORM_VARIANT_CLASSES: Record<'card' | 'plain', string> = {
  card: 'space-y-5 rounded-xl border border-slate-200 bg-white p-5 shadow-xs',
  plain: 'space-y-5',
}

const SECTION_VARIANT_CLASSES: Record<'card' | 'subtle' | 'plain', string> = {
  card: 'rounded-xl border border-slate-200 bg-white p-4',
  subtle: 'rounded-lg border border-slate-200 bg-slate-50 p-4',
  plain: 'border-t border-slate-200 pt-5',
}

/** Props for the {@link SectionedForm} container component. */
export interface SectionedFormProps extends Omit<ComponentProps<'form'>, 'title'> {
  title?: ReactNode
  description?: ReactNode
  headerActions?: ReactNode
  error?: string | null
  isSubmitting?: boolean
  disabled?: boolean
  variant?: 'card' | 'plain'
  headerClassName?: string
  bodyClassName?: string
  children: ReactNode
}

/** Props for a logical {@link FormSection} block within a sectioned form. */
export interface FormSectionProps {
  id?: string
  title: string
  description?: string
  icon?: ReactNode
  badge?: ReactNode
  actions?: ReactNode
  collapsible?: boolean
  defaultOpen?: boolean
  open?: boolean
  onOpenChange?: (open: boolean) => void
  variant?: 'card' | 'subtle' | 'plain'
  headingAs?: 'h2' | 'h3' | 'h4'
  className?: string
  headerClassName?: string
  contentClassName?: string
  children: ReactNode
}

/** Props for a labeled {@link FormField} wrapper with optional hint and error message. */
export interface FormFieldProps {
  label: string
  htmlFor?: string
  required?: boolean
  hint?: ReactNode
  error?: string | null
  labelExtra?: ReactNode
  className?: string
  children: ReactNode
}

/** Props for the {@link FormActions} footer action bar. */
export interface FormActionsProps {
  submitLabel?: string
  submittingLabel?: string
  cancelLabel?: string
  onCancel?: () => void
  isSubmitting?: boolean
  submitDisabled?: boolean
  sticky?: boolean
  leading?: ReactNode
  className?: string
  children?: ReactNode
}

/**
 * Accessible form section with optional collapsible behavior, icon, badge, and header actions.
 */
export function FormSection({
  id,
  title,
  description,
  icon,
  badge,
  actions,
  collapsible = false,
  defaultOpen = true,
  open,
  onOpenChange,
  variant = 'subtle',
  headingAs = 'h3',
  className = '',
  headerClassName = '',
  contentClassName = '',
  children,
}: FormSectionProps) {
  const generatedId = useId()
  const sectionId = id ?? generatedId
  const headingId = `${sectionId}-heading`
  const descriptionId = `${sectionId}-description`
  const contentId = `${sectionId}-content`

  const [uncontrolledOpen, setUncontrolledOpen] = useState(defaultOpen)
  const isControlled = open !== undefined
  const isOpen = collapsible ? (isControlled ? open : uncontrolledOpen) : true

  const HeadingTag = headingAs

  function handleToggle() {
    if (!collapsible) return
    const nextOpen = !isOpen
    if (!isControlled) {
      setUncontrolledOpen(nextOpen)
    }
    onOpenChange?.(nextOpen)
  }

  const headingContent = (
    <>
      {icon ? <span className="shrink-0 text-slate-500" aria-hidden="true">{icon}</span> : null}
      <span className="text-xs font-semibold uppercase tracking-wider text-slate-600">
        {title}
      </span>
      {badge ? (
        <span className="inline-flex items-center rounded-full bg-slate-200/70 px-2 py-0.5 text-caption font-medium text-slate-700">
          {badge}
        </span>
      ) : null}
    </>
  )

  return (
    <section
      id={sectionId}
      aria-labelledby={headingId}
      aria-describedby={description ? descriptionId : undefined}
      className={`${SECTION_VARIANT_CLASSES[variant]} ${className}`.trim()}
    >
      <div className={`flex flex-wrap items-center justify-between gap-2 ${headerClassName}`.trim()}>
        <HeadingTag id={headingId} className="m-0 flex min-w-0 flex-1 items-center">
          {collapsible ? (
            <button
              type="button"
              onClick={handleToggle}
              aria-expanded={isOpen}
              aria-controls={contentId}
              className="-mx-2 flex w-full items-center justify-between gap-2 rounded-lg px-2 py-1 text-left hover:bg-slate-100/70"
            >
              <span className="flex min-w-0 items-center gap-2">{headingContent}</span>
              <ChevronDown
                aria-hidden="true"
                className={`h-4 w-4 shrink-0 text-slate-500 transition-transform ${
                  isOpen ? 'rotate-0' : '-rotate-90'
                }`}
              />
            </button>
          ) : (
            <span className="flex min-w-0 items-center gap-2">{headingContent}</span>
          )}
        </HeadingTag>

        {actions ? <div className="flex shrink-0 items-center gap-2">{actions}</div> : null}
      </div>

      {description ? (
        <p id={descriptionId} className="mt-1 text-xs text-slate-500">
          {description}
        </p>
      ) : null}

      {isOpen ? (
        <div id={contentId} className={`mt-3 space-y-4 ${contentClassName}`.trim()}>
          {children}
        </div>
      ) : null}
    </section>
  )
}

/**
 * Standard form field wrapper pairing a label, control slot, optional hint, and validation error.
 */
export function FormField({
  label,
  htmlFor,
  required = false,
  hint,
  error,
  labelExtra,
  className = '',
  children,
}: FormFieldProps) {
  const labelElement = (
    <label htmlFor={htmlFor} className="block text-sm font-medium text-slate-700">
      {label}
      {required ? (
        <>
          <span aria-hidden="true" className="ml-0.5 text-red-600">*</span>
          <span className="sr-only"> (required)</span>
        </>
      ) : null}
    </label>
  )

  return (
    <div className={className}>
      {labelExtra ? (
        <div className="flex flex-wrap items-center justify-between gap-2">
          {labelElement}
          <div className="shrink-0">{labelExtra}</div>
        </div>
      ) : (
        labelElement
      )}

      <div className="mt-1">{children}</div>

      {error ? (
        <p role="alert" className="mt-1 text-xs text-red-700">
          {error}
        </p>
      ) : null}

      {hint ? <p className="mt-1 text-xs text-slate-500">{hint}</p> : null}
    </div>
  )
}

/**
 * Form footer bar providing standard Cancel/Submit controls or custom actions.
 */
export function FormActions({
  submitLabel = 'Save',
  submittingLabel = 'Saving...',
  cancelLabel = 'Cancel',
  onCancel,
  isSubmitting,
  submitDisabled = false,
  sticky = false,
  leading,
  className = '',
  children,
}: FormActionsProps) {
  const formState = use(SectionedFormContext)
  const submitting = isSubmitting ?? formState.isSubmitting
  const disableSubmit = submitDisabled || formState.disabled || submitting

  const stickyClasses = sticky
    ? 'sticky bottom-0 z-10 -mx-1 border-t border-slate-200 bg-white/95 px-1 pt-3 pb-1 backdrop-blur-xs'
    : 'border-t border-slate-200 pt-4'

  return (
    <div className={`flex flex-wrap items-center justify-between gap-3 ${stickyClasses} ${className}`.trim()}>
      {leading ? <div className="flex flex-wrap items-center gap-3">{leading}</div> : null}

      <div className="ml-auto flex flex-wrap items-center justify-end gap-2">
        {children !== undefined ? (
          children
        ) : (
          <>
            {onCancel ? (
              <button
                type="button"
                onClick={onCancel}
                disabled={submitting}
                className="inline-flex items-center justify-center rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
              >
                {cancelLabel}
              </button>
            ) : null}
            <button
              type="submit"
              disabled={disableSubmit}
              className="inline-flex items-center justify-center rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white shadow-xs hover:bg-indigo-700 disabled:opacity-50"
            >
              {submitting ? submittingLabel : submitLabel}
            </button>
          </>
        )}
      </div>
    </div>
  )
}

/**
 * Multi-section form container with optional header, error banner, and shared submission state.
 * Exposes `Section`, `Field`, and `Actions` subcomponents for compound usage.
 */
export function SectionedForm({
  title,
  description,
  headerActions,
  error,
  isSubmitting = false,
  disabled = false,
  variant = 'card',
  headerClassName = '',
  bodyClassName = '',
  className = '',
  children,
  ...formProps
}: SectionedFormProps) {
  const formId = useId()
  const titleId = `${formId}-title`
  const descriptionId = `${formId}-description`
  const hasHeader = Boolean(title || description || headerActions)

  return (
    <SectionedFormContext value={{ isSubmitting, disabled }}>
      <form
        aria-labelledby={title ? titleId : undefined}
        aria-describedby={description ? descriptionId : undefined}
        aria-busy={isSubmitting || undefined}
        className={`${FORM_VARIANT_CLASSES[variant]} ${className}`.trim()}
        {...formProps}
      >
        {hasHeader ? (
          <header
            className={`flex flex-wrap items-start justify-between gap-3 border-b border-slate-100 pb-3 ${headerClassName}`.trim()}
          >
            <div className="min-w-0 flex-1">
              {title ? (
                <h2 id={titleId} className="text-base font-semibold text-slate-900">
                  {title}
                </h2>
              ) : null}
              {description ? (
                <p id={descriptionId} className="mt-0.5 text-xs text-slate-500">
                  {description}
                </p>
              ) : null}
            </div>
            {headerActions ? (
              <div className="flex shrink-0 items-center gap-2">{headerActions}</div>
            ) : null}
          </header>
        ) : null}

        {error ? (
          <div
            role="alert"
            className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
          >
            {error}
          </div>
        ) : null}

        <div className={`space-y-4 ${bodyClassName}`.trim()}>{children}</div>
      </form>
    </SectionedFormContext>
  )
}

SectionedForm.Section = FormSection
SectionedForm.Field = FormField
SectionedForm.Actions = FormActions

export default SectionedForm
