/** Warning strip shown while Turbo Mode lets tools run without approval. */
export function TurboBanner({ onTurnOff, onHide }: { onTurnOff: () => void; onHide: () => void }) {
  const buttonClass =
    'shrink-0 rounded border border-amber-400 px-2 py-0.5 font-semibold hover:bg-amber-100 focus-visible:outline-2 focus-visible:outline-amber-700'
  return (
    <div
      role="region"
      aria-label="Turbo Mode is on"
      className="flex items-center justify-between gap-2 rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-xs text-amber-900"
    >
      <span>Turbo Mode: tools run without approval</span>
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
