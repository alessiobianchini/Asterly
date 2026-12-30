import type { AguiEvent } from '../types/api'

/**
 * Reads a run's SSE body: decodes the frames and hands each event to `onEvent`. Stops reading as soon as `isActive`
 * returns false, i.e. the reader moved to another room. Resolves true when a RUN_FINISHED/RUN_ERROR frame arrived,
 * false when the body ended without one (the stream was cut) and also false when it stopped on `isActive`, so the
 * caller checks it only while the room is still the active one.
 */
export async function readAguiEvents(
  body: ReadableStream<Uint8Array>,
  isActive: () => boolean,
  onEvent: (event: AguiEvent) => void,
): Promise<boolean> {
  const reader = body.getReader()
  const decoder = new TextDecoder()
  let buffer = ''
  let runEnded = false

  try {
    while (true) {
      const { done, value } = await reader.read()
      if (!isActive()) {
        break
      }

      if (done) {
        buffer += decoder.decode()
      } else {
        buffer += decoder.decode(value, { stream: true })
      }

      const frames = buffer.split(/\r?\n\r?\n/)
      buffer = done ? '' : (frames.pop() ?? '')

      for (const frame of frames) {
        if (!frame.trim()) continue
        const lines = frame
          .split(/\r?\n/)
          .filter((line) => line.startsWith('data:'))
          .map((line) => line.slice(5).trimStart())

        if (lines.length === 0) {
          continue
        }

        const rawJson = lines.join('\n')
        if (!rawJson || rawJson === '[DONE]') {
          continue
        }

        let parsed: AguiEvent
        try {
          parsed = JSON.parse(rawJson) as AguiEvent
        } catch {
          // Skip malformed SSE frame without aborting the stream.
          continue
        }

        // Before the handler: the server ended the run even if showing that fails.
        runEnded ||= parsed.type === 'RUN_FINISHED' || parsed.type === 'RUN_ERROR'
        try {
          onEvent(parsed)
        } catch {
          // Only the type: the event and the error can carry chat text (issue 1038).
          console.error(`Could not handle the stream event ${parsed.type}.`)
        }
      }

      if (done) {
        break
      }
    }
  } finally {
    await reader.cancel().catch(() => {})
    reader.releaseLock()
  }

  return runEnded
}
