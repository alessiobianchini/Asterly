import { APPROVAL_FLOOR_KEY, describeLockedSetting } from './settingsLocks'
import type { ApprovalPolicy } from '../../types/api'

/**
 * The one place that says what an administrator pinned (#830). The keys come from `GET /api/app-settings`, which
 * derives them from the configuration channels that hold against `appsettings.user.json` (`LockedSettings.Capture`),
 * so nothing here is guessed: an empty list is the honest "this install locks nothing" answer and renders no card.
 *
 * Locked values stay readable rather than hidden - a lock means "not yours to change", not "secret" - and the key
 * is named so an operator can find it in the same words the refusal and the startup log already use.
 */
export function ManagedSettingsCard({
  lockedKeys,
  approvalFloor,
}: {
  lockedKeys?: string[] | null
  approvalFloor?: ApprovalPolicy | null
}) {
  const keys = lockedKeys ?? []
  if (keys.length === 0) return null

  return (
    <section
      aria-labelledby="managed-settings-heading"
      className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm"
    >
      <h2 id="managed-settings-heading" className="text-lg font-semibold text-slate-900">
        Administrator-managed settings
      </h2>
      <p className="mt-1 text-sm text-slate-500">
        These are set by your organization and cannot be changed here. Ask your administrator to change them.
      </p>
      <ul className="mt-4 space-y-2">
        {keys.map((key) => {
          const described = describeLockedSetting(key)
          return (
            <li key={described.key} className="text-sm">
              <span className="font-medium text-slate-800">{described.label}</span>
              <span className="block text-xs text-slate-500">
                {described.reason}
                {described.key === APPROVAL_FLOOR_KEY && approvalFloor
                  ? ` Currently enforced: ${approvalFloor}.`
                  : ''}
              </span>
            </li>
          )
        })}
      </ul>
    </section>
  )
}
