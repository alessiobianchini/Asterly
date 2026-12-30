import { describe, expect, it } from 'vitest'
import type { RoomAutomationResponse, RoomAutomationState } from '../../types/api'
import { automationForCreate, automationPayload } from './roomsAutomationForm'

function stored(overrides: Partial<RoomAutomationResponse> = {}): RoomAutomationResponse {
  return {
    heartbeatEnabled: true,
    heartbeatMinutes: 30,
    watchdogEnabled: false,
    stallMinutes: 0,
    ...overrides,
  }
}

function form(overrides: Partial<RoomAutomationState> = {}): RoomAutomationState {
  return {
    heartbeatEnabled: false,
    heartbeatMinutes: 0,
    watchdogEnabled: false,
    stallMinutes: 0,
    etag: '',
    ...overrides,
  }
}

describe('automationPayload: the write for an existing room (issues 577/581)', () => {
  it('sends the switches and intervals and no text when nothing moved', () => {
    const state = stored({ heartbeatPrompt: 'IDLE: anything', watchdogMessage: 'IDLE: older' })
    const request = automationPayload(state, state)
    expect(request).toEqual({
      heartbeatEnabled: true,
      heartbeatMinutes: 30,
      watchdogEnabled: false,
      stallMinutes: 0,
    })
  })

  it('omits a text whose field the operator never edited', () => {
    const baseline = stored({ heartbeatPrompt: 'IDLE: the stored prompt' })
    const request = automationPayload(stored({ heartbeatPrompt: 'IDLE: the stored prompt' }), baseline)
    expect('heartbeatPrompt' in request).toBe(false)
  })

  it('omits a text that stayed blank on both sides', () => {
    const request = automationPayload(stored({ watchdogMessage: '' }), stored({ watchdogMessage: undefined }))
    expect('watchdogMessage' in request).toBe(false)
  })

  it('sends a blank text as a write that clears the override', () => {
    const request = automationPayload(stored({ heartbeatPrompt: '' }), stored({ heartbeatPrompt: 'IDLE: stored' }))
    expect(request.heartbeatPrompt).toBe('')
  })

  it('sends an edited text trimmed, so trailing whitespace never lands in the row', () => {
    const request = automationPayload(stored({ heartbeatPrompt: '  IDLE: new prompt  ' }), stored({ heartbeatPrompt: 'IDLE: stored' }))
    expect(request.heartbeatPrompt).toBe('IDLE: new prompt')
  })

  it('sends every non-blank text when there is no baseline to compare with', () => {
    const request = automationPayload(
      stored({ heartbeatPrompt: 'IDLE: typed', watchdogMessage: 'IDLE: nudged' }),
      null,
    )
    expect(request.heartbeatPrompt).toBe('IDLE: typed')
    expect(request.watchdogMessage).toBe('IDLE: nudged')
  })

  it('sends nothing for a text that is blank with a null baseline, because nothing was chosen', () => {
    const request = automationPayload(stored({ heartbeatPrompt: '' }), null)
    expect('heartbeatPrompt' in request).toBe(false)
  })

  it('sends only the text that moved, leaving the untouched one out of the write', () => {
    const baseline = stored({ heartbeatPrompt: 'IDLE: keep this one', watchdogMessage: 'IDLE: change this one' })
    const request = automationPayload(
      stored({ heartbeatPrompt: 'IDLE: keep this one', watchdogMessage: 'IDLE: replaced' }),
      baseline,
    )
    expect(request.heartbeatPrompt).toBeUndefined()
    expect(request.watchdogMessage).toBe('IDLE: replaced')
  })
})

describe('automationForCreate: the write for a room that was just created (issue 635)', () => {
  it('omits a job the operator never touched, so appsettings keeps deciding it', () => {
    expect(automationForCreate(form())).toEqual({})
    expect(Object.keys(automationForCreate(form({ heartbeatEnabled: true })))).toEqual(['heartbeatEnabled', 'heartbeatMinutes'])
  })

  it('includes both the switch and the interval of a job that was switched on', () => {
    const request = automationForCreate(form({ heartbeatEnabled: true, heartbeatMinutes: 15 }))
    expect(request).toEqual({ heartbeatEnabled: true, heartbeatMinutes: 15 })
    expect('watchdogEnabled' in request).toBe(false)
    expect('stallMinutes' in request).toBe(false)
  })

  it('includes a job whose interval was edited even while it stayed off', () => {
    const request = automationForCreate(form({ stallMinutes: 45 }))
    expect(request).toEqual({ watchdogEnabled: false, stallMinutes: 45 })
  })

  it('sends a text that was typed in, even for a job left off', () => {
    const request = automationForCreate(form({ watchdogMessage: 'IDLE: kept for later' }))
    expect(request).toEqual({ watchdogMessage: 'IDLE: kept for later' })
    expect('watchdogEnabled' in request).toBe(false)
    expect('stallMinutes' in request).toBe(false)
  })

  it('passes a create-form text through verbatim, unlike the edit write which trims', () => {
    const request = automationForCreate(form({ heartbeatEnabled: true, heartbeatPrompt: '  IDLE: padded  ' }))
    expect(request.heartbeatPrompt).toBe('  IDLE: padded  ')
  })
})
