import type { Dispatch, SetStateAction } from 'react'
import type { RoomAutomationState } from '../../types/api'
import { LimitedTextarea } from './LimitedTextarea'
import { clampInterval, intervalFor } from './roomsAutomationForm'
import { AUTOMATION_TEXT_MAX_LENGTH } from './textLimits'

/**
 * The automation section of the room form (issues 559/581/635): which jobs run without a message, how often, and
 * with what text, plus the two notices shown while that state is being read. Presentational only - the switches and
 * texts stay in the tab's state, so what counts as changed, what is sent on save and the ETag that guards the write
 * all remain the tab's decisions.
 */
export function RoomAutomationFields({
  automation,
  automationError,
  editingId,
  setAutomation,
  onRetry,
}: {
  automation: RoomAutomationState | null
  automationError: string | null
  editingId: string | null
  setAutomation: Dispatch<SetStateAction<RoomAutomationState | null>>
  onRetry: () => void
}) {
  return (
    <>
      {editingId && automationError !== null && (
        <div
          role="alert"
          className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
        >
          {automationError}
          <button
            type="button"
            onClick={onRetry}
            className="mt-2 block rounded-lg border border-red-300 bg-white px-2.5 py-1 text-xs font-medium text-red-700 hover:bg-red-100"
          >
            Try again
          </button>
        </div>
      )}

      {editingId && automation === null && automationError === null && (
        <div role="status" aria-busy="true" className="rounded-lg border border-slate-200 bg-slate-50 px-4 py-2.5 text-sm text-slate-600">
          Loading the automation state for this room...
        </div>
      )}

      {automation !== null && (
        <fieldset className="rounded-lg border border-slate-200 p-3">
          <legend className="px-1 text-sm font-medium text-slate-700">Room automation</legend>
          <p className="text-xs text-slate-500">
            Runs without waiting for a message. Defaults come from appsettings; changes apply on the next tick, no restart.
          </p>
          {!automation.heartbeatEnabled && !automation.watchdogEnabled && (
            // The edit form reads the server's effective state, so it can state the consequence outright. The
            // create form has sent nothing yet, so an appsettings default can still turn a job on there and the
            // wording has to stay conditional (issue 635).
            <p className="mt-1 text-xs text-slate-500">
              {editingId
                ? 'Both jobs are off, so this room will not resume on its own.'
                : 'Left as it is, this room will not resume on its own unless the appsettings defaults turn a job on.'}
            </p>
          )}
          <div className="mt-2 space-y-3">
            <div>
              <label className="flex items-center gap-2 text-sm text-slate-700">
                <input
                  type="checkbox"
                  aria-label="Heartbeat: prompt the bots on a schedule"
                  checked={automation.heartbeatEnabled}
                  onChange={(e) => setAutomation((a) => (a ? { ...a, heartbeatEnabled: e.target.checked, heartbeatMinutes: intervalFor(e.target.checked, a.heartbeatMinutes, 30) } : a))}
                />
                Heartbeat: prompt the bots on a schedule
              </label>
              {automation.heartbeatEnabled && (
                <label className="mt-1 flex items-center gap-2 pl-6 text-xs text-slate-600">
                  Every
                  <input
                    type="number"
                    min={1}
                    max={1440}
                    aria-label="Heartbeat interval in minutes"
                    value={automation.heartbeatMinutes}
                    onChange={(e) => setAutomation((a) => (a ? { ...a, heartbeatMinutes: clampInterval(e.target.value) } : a))}
                    className="w-20 rounded-lg border border-slate-300 px-2 py-1 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                  />
                  minutes
                </label>
              )}
              {automation.heartbeatEnabled && (
                <div className="mt-2 pl-6">
                  <label htmlFor="heartbeat-prompt" className="block text-xs text-slate-600">
                    Heartbeat prompt text
                  </label>
                  <LimitedTextarea
                    id="heartbeat-prompt"
                    rows={3}
                    limit={AUTOMATION_TEXT_MAX_LENGTH}
                    value={automation.heartbeatPrompt ?? ''}
                    onChange={(e) => setAutomation((a) => (a ? { ...a, heartbeatPrompt: e.target.value } : a))}
                    placeholder="What the room is asked when nothing is happening. Must contain 'IDLE:'."
                    className="mt-1 w-full rounded-lg border border-slate-300 px-2 py-1.5 text-xs text-slate-900 focus:border-indigo-500 focus:outline-none"
                  />
                  <p className="mt-1 text-xs text-slate-500">
                    Needs the marker <code>IDLE:</code>, because the automation reads it back from the replies.
                    Empty to use the default; the app always adds the <code>[heartbeat]</code> prefix.
                  </p>
                </div>
              )}
            </div>
            <div>
              <label className="flex items-center gap-2 text-sm text-slate-700">
                <input
                  type="checkbox"
                  checked={automation.watchdogEnabled}
                  onChange={(e) => setAutomation((a) => (a ? { ...a, watchdogEnabled: e.target.checked, stallMinutes: intervalFor(e.target.checked, a.stallMinutes, 10) } : a))}
                />
                Stall watchdog: nudge when a reply stalls
              </label>
              {automation.watchdogEnabled && (
                <label className="mt-1 flex items-center gap-2 pl-6 text-xs text-slate-600">
                  After
                  <input
                    type="number"
                    min={1}
                    max={1440}
                    aria-label="Stall watchdog threshold in minutes"
                    value={automation.stallMinutes}
                    onChange={(e) => setAutomation((a) => (a ? { ...a, stallMinutes: clampInterval(e.target.value) } : a))}
                    className="w-20 rounded-lg border border-slate-300 px-2 py-1 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                  />
                  minutes idle
                </label>
              )}
              {automation.watchdogEnabled && (
                <div className="mt-2 pl-6">
                  <label htmlFor="watchdog-message" className="block text-xs text-slate-600">
                    Stall watchdog message text
                  </label>
                  <LimitedTextarea
                    id="watchdog-message"
                    rows={3}
                    limit={AUTOMATION_TEXT_MAX_LENGTH}
                    value={automation.watchdogMessage ?? ''}
                    onChange={(e) => setAutomation((a) => (a ? { ...a, watchdogMessage: e.target.value } : a))}
                    placeholder="What an idle room is nudged with. Must contain 'IDLE:' and 'NEEDS-USER:'."
                    className="mt-1 w-full rounded-lg border border-slate-300 px-2 py-1.5 text-xs text-slate-900 focus:border-indigo-500 focus:outline-none"
                  />
                  <p className="mt-1 text-xs text-slate-500">
                    Needs the markers <code>IDLE:</code> and <code>NEEDS-USER:</code>; <code>{'{idle}'}</code>{' '}
                    is replaced with the minutes the room has waited. Empty to use the default, and the app always
                    adds the <code>[watchdog]</code> prefix.
                  </p>
                </div>
              )}
            </div>
          </div>
        </fieldset>
      )}
    </>
  )
}
