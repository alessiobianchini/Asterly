import { Zap } from 'lucide-react'
import type { useTurboMode } from '../hooks/useTurboMode'
import { ManagedSettingBadge } from './settings/ManagedSettingBadge'
import { TURBO_LOCK_KEY } from './settings/settingsLocks'

/** The Turbo Mode switch in the chat header, with the text that says who manages it. */
export function TurboModeControl({ turbo }: { turbo: ReturnType<typeof useTurboMode> }) {
  return (
    <>
      <button
        type="button"
        aria-pressed={turbo.isEffective}
        aria-keyshortcuts="Control+Shift+T"
        aria-disabled={turbo.isInert ? true : undefined}
        disabled={turbo.isInert}
        aria-describedby={turbo.isLocked ? 'turbo-mode-description turbo-managed-note' : 'turbo-mode-description'}
        onClick={() => void turbo.toggle()}
        title={turbo.isLocked
          ? undefined
          : 'Turbo Mode: every tool call runs without approval, no supervisor (Ctrl+Shift+T)'}
        className={`inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1.5 text-xs font-medium focus-visible:outline-2 focus-visible:outline-indigo-600 disabled:cursor-not-allowed disabled:opacity-50 ${
          turbo.isEffective
            ? 'border-amber-300 bg-amber-50 text-amber-800'
            : 'border-slate-200 text-slate-700 hover:bg-slate-50'
        }`}
      >
        <Zap className="h-3.5 w-3.5" />
        Turbo{' '}
        <span
          className={`rounded px-1.5 py-0.5 text-micro font-bold tracking-wide ${
            turbo.isEffective
              ? 'bg-amber-200 text-amber-900'
              : 'bg-slate-100 text-slate-600'
          }`}
        >
          {turbo.isEffective ? 'ON' : 'OFF'}
        </span>
      </button>
      {/* #918: the reason sits next to the control as text, never only in a tooltip - a disabled button
          takes neither pointer nor keyboard focus, so a tooltip would be unreachable. One visible <p>
          carries the marker and the sentence, and is named in aria-describedby above. */}
      {turbo.isLocked && (
        <p id="turbo-managed-note" className="text-xs text-slate-500">
          <ManagedSettingBadge label="Managed by your organization" keyName={TURBO_LOCK_KEY} className="mr-1.5" />
          {turbo.managedReason}
          {turbo.exitHint}
        </p>
      )}
      {turbo.locks.pending && !turbo.isLocked && (
        <p
          role="status"
          aria-label="Turbo Mode managed state"
          className="text-xs text-slate-500"
        >
          Checking whether your organization manages Turbo Mode…
        </p>
      )}
      {turbo.locks.failed && !turbo.isLocked && (
        <p role="status" aria-label="Turbo Mode managed state" className="text-xs text-amber-700">
          Couldn't read whether Turbo Mode is managed.{' '}
          <button type="button" onClick={turbo.locks.retry} className="font-medium underline">Retry</button>
        </p>
      )}
      <span role="status" className="sr-only">
        {turbo.announcement}
      </span>
      <span id="turbo-mode-description" className="sr-only">
        Turbo Mode runs every tool call without approval.
      </span>
    </>
  )
}
