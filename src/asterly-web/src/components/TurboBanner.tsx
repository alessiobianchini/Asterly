/** Warning strip shown while Turbo Mode lets tools run without approval. */
export function TurboBanner({ managed = false, onTurnOff, onHide }: { managed?: boolean; onTurnOff: () => void; onHide: () => void }) {
  const buttonClass =
    'shrink-0 rounded border border-amber-400 px-2 py-0.5 font-semibold hover:bg-amber-100 focus-visible:outline-2 focus-visible:outline-amber-700'
  return (
    <div
      role="region"
      aria-label={managed ? 'Turbo Mode is disabled' : 'Turbo Mode is on'}
      className="flex items-center justify-between gap-2 rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-xs text-amber-900"
    >
      {/* #923: `TurboModePolicy.Effective` = `roomTurboModeEnabled && IsAllowed`, so a stored yes under a managed
          `TurboMode:Allowed=false` runs nothing unsupervised - the strip must not claim it does. #924 F2: the
          Turn off action stays available in both modes, because RoomsEndpoints refuses only `enabled && !IsAllowed`
          ("turning it off is always allowed, otherwise the policy would itself lock a room into the state it
          forbids"), so this is the one control that clears a stale flag instead of only announcing. */}
      <span>{managed ? 'Turbo Mode is disabled by your organization' : 'Turbo Mode: tools run without approval'}</span>
      <span className="flex shrink-0 gap-2">
        <button type="button" onClick={onHide} className={buttonClass}>
          Hide
        </button>
        <button type="button" onClick={() => void onTurnOff()} className={buttonClass}>
          Turn off
        </button>
      </span>
    </div>
  )
}
