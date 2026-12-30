import type {
  RoomAutomationRequest,
  RoomAutomationResponse,
  RoomAutomationState,
} from '../../types/api'

/** Same bounds the API validates (RoomAutomationOverride.Min/MaxIntervalMinutes); blank or NaN falls back to 1. */
export function clampInterval(raw: string): number {
  const parsed = Number(raw)
  if (!Number.isFinite(parsed)) return 1
  return Math.min(1440, Math.max(1, Math.floor(parsed)))
}

/**
 * A job that is off reports interval 0, so switching it on would otherwise show an empty field and post "on at 0".
 * Seeding the default keeps what the form displays equal to what the server resolves.
 */
export function intervalFor(enabled: boolean, minutes: number, fallback: number): number {
  if (!enabled) return minutes
  return minutes > 0 ? minutes : fallback
}

/**
 * What a room that has never been configured looks like: both jobs off and no interval chosen. Used as the starting
 * point of the create form, where there is no stored state to read, so the switches show the same defaults the
 * server would resolve rather than an empty field.
 */
export function unsetAutomation(): RoomAutomationState {
  return { heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0, etag: '' }
}

/**
 * The write for a room that has just been created. A job the operator never touched is left out instead of sent as
 * an explicit false, so it keeps inheriting appsettings: an override row has to say only what was chosen here.
 */
export function automationForCreate(state: RoomAutomationState): RoomAutomationRequest {
  const request: RoomAutomationRequest = {}
  if (state.heartbeatEnabled || state.heartbeatMinutes > 0) {
    request.heartbeatEnabled = state.heartbeatEnabled
    request.heartbeatMinutes = state.heartbeatMinutes
  }
  if (state.watchdogEnabled || state.stallMinutes > 0) {
    request.watchdogEnabled = state.watchdogEnabled
    request.stallMinutes = state.stallMinutes
  }
  // The create form starts with no text at all, so anything in the field was typed here; a job whose text stayed
  // untouched sends nothing, which is what lets the room keep inheriting appsettings (issue 581).
  if (state.heartbeatPrompt) request.heartbeatPrompt = state.heartbeatPrompt
  if (state.watchdogMessage) request.watchdogMessage = state.watchdogMessage
  return request
}

/** Ceiling mirrored from RoomAutomationOverride.MaxTextLength; the server rejects a longer text with 400. */
export const AUTOMATION_TEXT_MAX_LENGTH = 4000

/**
 * The automation write for an existing room (issue 581). The switches always go, because the form shows the
 * effective state; a text goes only if it actually moved - omitting the key keeps what is stored, so a field the
 * operator never edited must not pin a copy of the current default into the override row. That would detach the
 * room from future appsettings edits, which is the whole point of having no row.
 */
export function automationPayload(
  state: RoomAutomationResponse,
  baseline: RoomAutomationResponse | null,
): RoomAutomationRequest {
  const request: RoomAutomationRequest = {
    heartbeatEnabled: state.heartbeatEnabled,
    heartbeatMinutes: state.heartbeatMinutes,
    watchdogEnabled: state.watchdogEnabled,
    stallMinutes: state.stallMinutes,
  }
  // Blank is a meaningful write: it clears the stored text so the default applies again.
  if ((state.heartbeatPrompt ?? '') !== (baseline?.heartbeatPrompt ?? '')) {
    request.heartbeatPrompt = state.heartbeatPrompt?.trim() ?? ''
  }
  if ((state.watchdogMessage ?? '') !== (baseline?.watchdogMessage ?? '')) {
    request.watchdogMessage = state.watchdogMessage?.trim() ?? ''
  }
  return request
}
