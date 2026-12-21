import { ShieldCheck } from 'lucide-react'

/**
 * The "Managed" marker for a setting an administrator pinned (#830). It is a label, not a tooltip: the reason is in
 * the accessible description of whatever it annotates, so a keyboard or screen-reader user hears both the fact that
 * the control is managed and which policy sets it, without needing a hover. The icon is aria-hidden because it adds
 * no information the text does not already carry, and colour is never the only signal.
 */
export function ManagedSettingBadge({
  label = 'Managed',
  keyName,
  className = '',
}: {
  label?: string
  keyName?: string
  className?: string
}) {
  return (
    <span
      className={`inline-flex items-center gap-1 rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-700 ${className}`}
      title={keyName ? `Set by your organization (${keyName}).` : 'Set by your organization.'}
    >
      <ShieldCheck className="h-3 w-3" aria-hidden="true" />
      {label}
    </span>
  )
}

/**
 * The sentence a managed control adds below itself: what is managed, which configuration key decides it, and where
 * to change it. Rendered as a `<p>` linked with `aria-describedby` so the reason is announced with the control.
 */
export function ManagedSettingNote({ reason, id }: { reason: string; id?: string }) {
  return (
    <p id={id} className="mt-1 text-xs text-slate-500">
      {reason}
    </p>
  )
}
