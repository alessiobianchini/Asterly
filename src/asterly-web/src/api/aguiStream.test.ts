import { afterEach, describe, expect, it, vi } from 'vitest'
import { readAguiEvents } from './aguiStream'
import type { AguiEvent } from '../types/api'

function controllableBody() {
  let controller!: ReadableStreamDefaultController<Uint8Array>
  const cancel = vi.fn()
  const body = new ReadableStream<Uint8Array>({
    start(c) {
      controller = c
    },
    cancel,
  })
  const encoder = new TextEncoder()
  return {
    body,
    cancel,
    send: (text: string) => controller.enqueue(encoder.encode(text)),
    close: () => controller.close(),
  }
}

const frame = (type: string, extra: object = {}) => `data: ${JSON.stringify({ type, ...extra })}\n\n`
const types = (onEvent: ReturnType<typeof vi.fn>) => onEvent.mock.calls.map(([event]) => (event as AguiEvent).type)

describe('readAguiEvents', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it.each(['RUN_FINISHED', 'RUN_ERROR'])('resolves true when %s arrived', async (terminal) => {
    const stream = controllableBody()
    const onEvent = vi.fn()
    const reading = readAguiEvents(stream.body, () => true, onEvent)
    stream.send(frame('TEXT_MESSAGE_START') + frame(terminal))
    stream.close()

    expect(await reading).toBe(true)
    expect(types(onEvent)).toEqual(['TEXT_MESSAGE_START', terminal])
  })

  it('resolves false when the body ends without a terminal event', async () => {
    const stream = controllableBody()
    const onEvent = vi.fn()
    const reading = readAguiEvents(stream.body, () => true, onEvent)
    stream.send(frame('TEXT_MESSAGE_START'))
    stream.close()

    expect(await reading).toBe(false)
    expect(types(onEvent)).toEqual(['TEXT_MESSAGE_START'])
  })

  it('stops, cancels the body and resolves false once the reader is no longer active', async () => {
    const stream = controllableBody()
    let active = true
    const onEvent = vi.fn(() => {
      active = false
    })
    const reading = readAguiEvents(stream.body, () => active, onEvent)
    stream.send(frame('TEXT_MESSAGE_START'))
    await vi.waitFor(() => expect(onEvent).toHaveBeenCalledTimes(1))
    stream.send(frame('RUN_FINISHED'))

    expect(await reading).toBe(false)
    expect(types(onEvent)).toEqual(['TEXT_MESSAGE_START'])
    expect(stream.cancel).toHaveBeenCalled()
  })

  it('joins an event split over two chunks and skips a malformed frame without logging it', async () => {
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {})
    const stream = controllableBody()
    const onEvent = vi.fn()
    const reading = readAguiEvents(stream.body, () => true, onEvent)
    const whole = frame('RUN_FINISHED')
    stream.send('data: {not json\n\n' + whole.slice(0, 12))
    stream.send(whole.slice(12))
    stream.close()

    expect(await reading).toBe(true)
    expect(types(onEvent)).toEqual(['RUN_FINISHED'])
    expect(logged).not.toHaveBeenCalled()
  })

  // Issue 1038: a failure in the caller's handler was dropped as if the frame were malformed.
  it('reports a handler failure by event type only, keeps reading and still ends the run', async () => {
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {})
    const stream = controllableBody()
    const onEvent = vi.fn((event: AguiEvent) => {
      if (event.type !== 'TEXT_MESSAGE_END') throw new Error(`cannot render ${JSON.stringify(event)}`)
    })
    const reading = readAguiEvents(stream.body, () => true, onEvent)
    stream.send(frame('TEXT_MESSAGE_CONTENT', { delta: 'private text' }) + frame('TEXT_MESSAGE_END') + frame('RUN_FINISHED'))
    stream.close()

    expect(await reading).toBe(true)
    expect(types(onEvent)).toEqual(['TEXT_MESSAGE_CONTENT', 'TEXT_MESSAGE_END', 'RUN_FINISHED'])
    expect(logged).toHaveBeenCalledTimes(2)
    expect(JSON.stringify(logged.mock.calls)).toContain('TEXT_MESSAGE_CONTENT')
    expect(logged.mock.calls.flat().map(String).join(' ')).not.toContain('private text')
  })
})
