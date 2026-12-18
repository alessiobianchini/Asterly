import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { ChatMessage } from './ChatMessage'
import { MAX_MESSAGE_LENGTH } from '../chatLimits'
import type { ChatMessageResponse } from '../types/api'

function botMessage(toolCalls: ChatMessageResponse['toolCalls']): ChatMessageResponse {
  return {
    id: 'm1',
    chatRoomId: 'r1',
    role: 'assistant',
    botDefinitionId: 'b1',
    senderName: 'Dev',
    content: 'Done.',
    createdAt: '2026-11-30T10:00:00Z',
    toolCalls,
  } as ChatMessageResponse
}

function renderMessage(msg: ChatMessageResponse) {
  return render(
    <ChatMessage
      msg={msg}
      isLastUserMessage={false}
      isStreaming={false}
      copied={false}
      onCopy={vi.fn()}
      onSend={vi.fn()}
      onResend={vi.fn()}
    />,
  )
}

describe('ChatMessage tool call detail', () => {
  it('offers the arguments and the duration of a finished call in a collapsed disclosure', () => {
    renderMessage(
      botMessage([{ id: 'c1', name: 'terminal_exec', status: 'done', arguments: '{"command":"dir"}', durationMs: 1500 }]),
    )

    expect(screen.getByText('Used terminal_exec')).toBeInTheDocument()
    const summary = screen.getByText(/details: terminal_exec/i)
    expect(summary).toHaveTextContent('1.5 s')
    const details = summary.closest('details')!
    expect(details).not.toHaveAttribute('open')
    expect(details).toHaveTextContent('{"command":"dir"}')
  })

  it('says when the arguments were cut', () => {
    renderMessage(botMessage([{ id: 'c1', name: 'write_file', status: 'done', arguments: '{"content":"xx', argumentsTruncated: true }]))

    expect(screen.getByText(/truncated/i)).toBeInTheDocument()
  })

  it('renders only the pill for a call without detail', () => {
    renderMessage(botMessage([{ id: 'c1', name: 'list', status: 'done' }]))

    expect(screen.getByText('Used list')).toBeInTheDocument()
    expect(screen.queryByText(/details:/i)).not.toBeInTheDocument()
  })

  it('labels a refused tool call for assistive technology', () => {
    renderMessage(botMessage([{ id: 'c1', name: 'terminal_exec', status: 'refused', error: 'not read-only' }]))

    expect(screen.getByRole('status', { name: 'Refused: terminal_exec (not read-only)' })).toBeInTheDocument()
  })
})

describe('ChatMessage answer layer', () => {
  it('strips leaked tool markup from the visible answer', () => {
    renderMessage({ ...botMessage([]), content: 'All good.</tool_call>\n<tool_call>' })

    expect(screen.getByText('All good.')).toBeInTheDocument()
    expect(screen.queryByText(/tool_call/)).not.toBeInTheDocument()
  })

  it('replaces the stored placeholder with a count of the steps', () => {
    renderMessage({
      ...botMessage([
        { id: 'c1', name: 'terminal_exec', status: 'done' },
        { id: 'c2', name: 'read_file', status: 'done' },
      ]),
      content: '(tools executed, no text response)',
    })

    expect(screen.getByText('Worked on it: 2 steps')).toBeInTheDocument()
    expect(screen.queryByText(/no text response/)).not.toBeInTheDocument()
  })
})

describe('ChatMessage automation row', () => {
  it.each([
    ['[heartbeat] Check the open issues.', /automation: heartbeat/i],
    ['[watchdog] The run looks stuck.', /automation: watchdog/i],
  ])('collapses %s into one labelled row', (content, label) => {
    renderMessage({ ...botMessage([]), role: 'user', senderName: 'You', content })

    const summary = screen.getByText(label)
    const details = summary.closest('details')!
    expect(details).not.toHaveAttribute('open')
    expect(details).toHaveTextContent(content.replace(/^\[\w+\]\s*/, ''))
    expect(screen.queryByRole('button', { name: /copy message/i })).not.toBeInTheDocument()
  })

  it('leaves an ordinary user message alone', () => {
    renderMessage({ ...botMessage([]), role: 'user', content: 'hello' })

    expect(screen.queryByText(/automation:/i)).not.toBeInTheDocument()
    expect(screen.getByText('hello')).toBeInTheDocument()
  })
})

describe('ChatMessage activity summary', () => {
  const many = [
    ...Array.from({ length: 5 }, (_, i) => ({ id: `t${i}`, name: 'terminal_exec', status: 'done' as const })),
    { id: 'r1', name: 'read_file', status: 'done' as const },
    { id: 'f1', name: 'write_file', status: 'failed' as const, error: 'disk full' },
  ]

  it('folds a long run of calls into one summary line and keeps the failed call visible', () => {
    renderMessage(botMessage(many))

    const summary = screen.getByText('7 steps: 5 terminal_exec, 1 read_file, 1 write_file')
    const details = summary.closest('details')!
    expect(details).not.toHaveAttribute('open')
    // The failed call is outside the folded group, readable without expanding.
    expect(screen.getByText('Failed: write_file (disk full)').closest('details')).toBeNull()
    expect(details).toHaveTextContent('Used read_file')
  })

  it('keeps one pill per call when there are only a few', () => {
    renderMessage(botMessage(many.slice(0, 3)))

    expect(screen.queryByText(/steps:/)).not.toBeInTheDocument()
    expect(screen.getAllByText('Used terminal_exec')).toHaveLength(3)
  })
})

describe('ChatMessage accessible names', () => {
  const calls = [
    { id: 'c1', name: 'terminal_exec', status: 'done' as const, arguments: '{"command":"dir"}', durationMs: 1500 },
    { id: 'c2', name: 'write_file', status: 'failed' as const, error: 'disk full' },
  ]

  it('names the call disclosure with the sender so several bots are distinguishable', () => {
    const { container } = renderMessage(botMessage(calls))

    const summary = container.querySelector('summary') as HTMLElement
    // The differentiator is content, not an aria-label: a summary named by attribute is read inconsistently
    // across browsers, so the sender has to be in the element's own text.
    expect(summary).not.toHaveAttribute('aria-label')
    expect(summary).toHaveTextContent('by Dev')
  })

  it('names the reasoning disclosure with the sender', () => {
    renderMessage({ ...botMessage([]), reasoning: 'I will check the tests.' })

    const summary = screen.getByText('Thinking').closest('summary') as HTMLElement
    expect(summary).not.toHaveAttribute('aria-label')
    expect(summary).toHaveTextContent('by Dev')
  })

  it('does not read the same tool failure twice', () => {
    const { container } = renderMessage(botMessage(calls))

    // The error appears once: in the pill text. The tooltip that used to repeat it is gone.
    expect(screen.getAllByText(/Failed: write_file/)).toHaveLength(1)
    expect(container.querySelector('[title="disk full"]')).toBeNull()
  })

  it('summarizes a folded run in one disclosure named after its content', () => {
    renderMessage(
      botMessage([
        ...Array.from({ length: 5 }, (_, i) => ({ id: `t${i}`, name: 'terminal_exec', status: 'done' as const })),
        { id: 'f1', name: 'write_file', status: 'failed' as const, error: 'disk full' },
      ]),
    )

    const folded = screen.getByText(/^6 steps:/).closest('summary') as HTMLElement
    expect(folded).not.toHaveAttribute('aria-label')
    expect(folded).toHaveTextContent('show earlier steps by Dev')
  })

  it('names the disclosures of two bots that ran the same tools differently', () => {
    const both = (senderName: string, id: string, reasoning: string) => (
      { ...botMessage(calls), id, senderName, reasoning }
    )
    render(
      <>
        <ChatMessage
          msg={both('Dev', 'm1', 'Checking the tests.')}
          isLastUserMessage={false}
          isStreaming={false}
          copied={false}
          onCopy={vi.fn()}
          onSend={vi.fn()}
          onResend={vi.fn()}
        />
        <ChatMessage
          msg={both('Critic', 'm2', 'Checking the risks.')}
          isLastUserMessage={false}
          isStreaming={false}
          copied={false}
          onCopy={vi.fn()}
          onSend={vi.fn()}
          onResend={vi.fn()}
        />
      </>,
    )

    // Same tool names and same counts in both bubbles: only the sender text tells them apart, and it has to be
    // content (an aria-label on <summary> is read inconsistently, so the qualifier could be lost entirely).
    const disclosures = screen.getAllByText('Thinking').map((el) => el.closest('summary') as HTMLElement)
    expect(disclosures).toHaveLength(2)
    expect(disclosures[0]).toHaveTextContent('by Dev')
    expect(disclosures[1]).toHaveTextContent('by Critic')

    const details = screen.getAllByText(/^Details: terminal_exec/).map((el) => el.closest('summary') as HTMLElement)
    expect(details).toHaveLength(2)
    expect(details[0]).toHaveTextContent('by Dev')
    expect(details[1]).toHaveTextContent('by Critic')
  })
})

// Issue 553: a queued message can still be rewritten or dropped until the run reads it.
function queuedUserMessage(overrides: Partial<ChatMessageResponse> = {}): ChatMessageResponse {
  return {
    id: 'q1',
    chatRoomId: 'r1',
    role: 'user',
    botDefinitionId: null,
    senderName: 'User',
    content: 'Please redo the release plan with the dates from the wiki.',
    createdAt: '2026-11-30T10:00:00Z',
    queued: true,
    ...overrides,
  } as ChatMessageResponse
}

function renderQueued(
  msg: ChatMessageResponse,
  props: Partial<Parameters<typeof ChatMessage>[0]> = {},
) {
  return render(
    <ChatMessage
      msg={msg}
      isLastUserMessage={false}
      isStreaming={true}
      copied={false}
      onCopy={vi.fn()}
      onSend={vi.fn()}
      onResend={vi.fn()}
      onEditQueued={vi.fn(async () => null)}
      onDeleteQueued={vi.fn(async () => null)}
      {...props}
    />,
  )
}

describe('ChatMessage queued message controls', () => {
  it('offers Edit and Delete on a queued user message, named after its text', () => {
    const msg = queuedUserMessage()
    renderQueued(msg)

    // The name carries the first 40 characters, derived here so the rule is stated once instead of hand-counted.
    const excerpt = msg.content.slice(0, 40)
    expect(screen.getByRole('button', { name: `Edit queued message: ${excerpt}` })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: `Delete queued message: ${excerpt}` })).toBeInTheDocument()
  })

  it('keeps the queued controls always visible instead of hiding them behind hover', () => {
    const { container } = renderQueued(queuedUserMessage())

    // The action bar of a user bubble is opacity-0 until hover/focus, which is invisible on touch and
    // unannounced for screen readers; the queued controls must not inherit that.
    const edit = screen.getByRole('button', { name: /^Edit queued message/ })
    expect(container.querySelector('[aria-label^="Edit queued message"]')).toBe(edit)
    expect(edit.closest('[class*="opacity-0"]')).toBeNull()
  })

  it('shows no queued controls on a message that is not queued', () => {
    renderQueued(queuedUserMessage({ queued: undefined }))

    expect(screen.queryByRole('status', { name: /Queued:/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /queued message/i })).not.toBeInTheDocument()
  })

  it('opens an editor holding the current text and saves the new one with the text it replaced', async () => {
    const onEditQueued = vi.fn(async () => null)
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    const field = await screen.findByRole('textbox', { name: 'Queued message text' })
    expect(field).toHaveValue('Please redo the release plan with the dates from the wiki.')

    fireEvent.change(field, { target: { value: '  Cancel the release plan.  ' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(onEditQueued).toHaveBeenCalledWith('q1', 'Cancel the release plan.', 'Please redo the release plan with the dates from the wiki.'))
  })

  it('saves with Cmd+Enter, closes on Escape and returns focus to the Edit button', async () => {
    const onEditQueued = vi.fn(async () => null)
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    const field = await screen.findByRole('textbox', { name: 'Queued message text' })
    fireEvent.change(field, { target: { value: 'Saved by shortcut.' } })
    fireEvent.keyDown(field, { key: 'Enter', metaKey: true })
    await waitFor(() => expect(onEditQueued).toHaveBeenCalledTimes(1))

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    const reopened = await screen.findByRole('textbox', { name: 'Queued message text' })
    fireEvent.keyDown(reopened, { key: 'Escape' })
    await waitFor(() => expect(screen.queryByRole('textbox', { name: 'Queued message text' })).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: /^Edit queued message/ })).toHaveFocus()
  })

  it('refuses to save a blank or over-long text, with the same counter rules as the composer', async () => {
    const onEditQueued = vi.fn(async () => null)
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    const field = await screen.findByRole('textbox', { name: 'Queued message text' })

    fireEvent.change(field, { target: { value: '   ' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    expect(onEditQueued).not.toHaveBeenCalled()
    expect(field).toHaveAttribute('aria-invalid', 'true')

    fireEvent.change(field, { target: { value: 'x'.repeat(MAX_MESSAGE_LENGTH + 1) } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    expect(onEditQueued).not.toHaveBeenCalled()
    expect(field).toHaveAccessibleDescription(/limit of/i)
  })

  it('cancels the edit without calling anything and leaves the original text on screen', async () => {
    const onEditQueued = vi.fn(async () => null)
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    const field = await screen.findByRole('textbox', { name: 'Queued message text' })
    fireEvent.change(field, { target: { value: 'Discarded text.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('textbox', { name: 'Queued message text' })).not.toBeInTheDocument())
    expect(onEditQueued).not.toHaveBeenCalled()
    expect(screen.getByText('Please redo the release plan with the dates from the wiki.')).toBeInTheDocument()
  })

  it('marks the row busy while a save or delete is in flight', async () => {
    let release = () => {}
    const onEditQueued = vi.fn(
      () =>
        new Promise<null>((resolve) => {
          release = () => resolve(null)
        }),
    )
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    fireEvent.change(await screen.findByRole('textbox', { name: 'Queued message text' }), { target: { value: 'Pending text.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    // The busy flag belongs on a container that holds both controls; assert it by containment, not by
    // hopping up the DOM, so the markup may change shape without breaking the contract.
    await waitFor(() => expect(document.querySelector('[aria-busy="true"]')).not.toBeNull())
    expect(screen.getByLabelText(/Edit queued message/).closest('[aria-busy="true"]')).not.toBeNull()
    expect(screen.getByLabelText(/Delete queued message/).closest('[aria-busy="true"]')).not.toBeNull()
    expect(screen.getByLabelText(/Edit queued message/)).toBeDisabled()
    expect(screen.getByLabelText(/Delete queued message/)).toBeDisabled()

    release()
    await waitFor(() => expect(document.querySelector('[aria-busy="true"]')).toBeNull())
  })

  it('asks for confirmation before deleting, then deletes once', async () => {
    const onDeleteQueued = vi.fn(async () => null)
    renderQueued(queuedUserMessage(), { onDeleteQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Delete queued message/ }))
    expect(onDeleteQueued).not.toHaveBeenCalled()
    fireEvent.click(screen.getByRole('button', { name: 'Confirm delete' }))

    await waitFor(() => expect(onDeleteQueued).toHaveBeenCalledWith('q1'))
    expect(onDeleteQueued).toHaveBeenCalledTimes(1)
  })

  it('reverts the delete confirmation on Escape without calling anything', async () => {
    const onDeleteQueued = vi.fn(async () => null)
    renderQueued(queuedUserMessage(), { onDeleteQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Delete queued message/ }))
    fireEvent.keyDown(screen.getByRole('button', { name: 'Confirm delete' }), { key: 'Escape' })

    await waitFor(() => expect(screen.queryByRole('button', { name: 'Confirm delete' })).not.toBeInTheDocument())
    expect(onDeleteQueued).not.toHaveBeenCalled()
    expect(screen.getByRole('button', { name: /^Delete queued message/ })).toBeInTheDocument()
  })

  it('explains that the bots already read it and offers to send the text as a new message', async () => {
    const onEditQueued = vi.fn(async () => 'already-read' as string | null)
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    fireEvent.change(await screen.findByRole('textbox', { name: 'Queued message text' }), { target: { value: 'Too late text.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    const notice = await screen.findByRole('status', { name: 'Queued message not changed' })
    expect(notice).toHaveTextContent(/The bots already read it\./i)
    // The text the user typed must survive the conflict, so it can still be sent.
    expect(notice).toHaveTextContent('Too late text.')
    fireEvent.click(within(notice).getByRole('button', { name: 'Send as new message' }))
    expect(onEditQueued).toHaveBeenCalledTimes(1)
  })

  it('says the message changed elsewhere when another tab won the race', async () => {
    const onEditQueued = vi.fn(async () => 'changed' as string | null)
    renderQueued(queuedUserMessage(), { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    fireEvent.change(await screen.findByRole('textbox', { name: 'Queued message text' }), { target: { value: 'Written by tab 2.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))

    const notice = await screen.findByRole('status', { name: 'Queued message not changed' })
    expect(notice).toHaveTextContent(/changed since you loaded it/i)
    expect(screen.queryByText(/The bots already read it/i)).not.toBeInTheDocument()
  })

  it('says it was never delivered when the text was gone after a restart', async () => {
    const onDeleteQueued = vi.fn(async () => 'not-queued' as string | null)
    renderQueued(queuedUserMessage(), { onDeleteQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Delete queued message/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Confirm delete' }))

    const notice = await screen.findByRole('status', { name: 'Queued message not changed' })
    // A row left over from a previous process is neither read nor queued: "already read" would be a lie.
    expect(notice).toHaveTextContent(/is not queued anymore/i)
    expect(notice).not.toHaveTextContent(/already read/i)
  })

  // Issue 678: the reset used to live in effects, which committed the stale draft and painted it before dropping it.
  // These two pin the behaviour the render-time comparison must keep: one clears per row, one per message.
  it('drops an open editor when the stored text changes underneath it, keeping the row free of the stale draft', async () => {
    const msg = queuedUserMessage()
    const { rerender } = renderQueued(msg)

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    fireEvent.change(await screen.findByRole('textbox', { name: 'Queued message text' }), { target: { value: 'Typed here, never saved.' } })

    rerender(<ChatMessage
      msg={{ ...msg, content: 'Saved by another tab.' }}
      isLastUserMessage={false}
      isStreaming={true}
      copied={false}
      onCopy={vi.fn()}
      onSend={vi.fn()}
      onResend={vi.fn()}
      onEditQueued={vi.fn(async () => null)}
      onDeleteQueued={vi.fn(async () => null)}
    />)

    expect(screen.queryByRole('textbox', { name: 'Queued message text' })).not.toBeInTheDocument()
    expect(screen.getByText('Saved by another tab.')).toBeInTheDocument()
    expect(screen.queryByText('Typed here, never saved.')).not.toBeInTheDocument()
  })

  it('keeps the conflict notice of a row across its own text updates and drops it only on another message', async () => {
    const msg = queuedUserMessage()
    const onEditQueued = vi.fn(async () => 'changed' as string | null)
    const { rerender } = renderQueued(msg, { onEditQueued })

    fireEvent.click(screen.getByRole('button', { name: /^Edit queued message/ }))
    fireEvent.change(await screen.findByRole('textbox', { name: 'Queued message text' }), { target: { value: 'Written by tab 2.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    const notice = await screen.findByRole('status', { name: 'Queued message not changed' })
    expect(notice).toHaveTextContent('Written by tab 2.')

    rerender(<ChatMessage
      msg={{ ...msg, content: 'It changed while the notice was up.' }}
      isLastUserMessage={false}
      isStreaming={true}
      copied={false}
      onCopy={vi.fn()}
      onSend={vi.fn()}
      onResend={vi.fn()}
      onEditQueued={onEditQueued}
      onDeleteQueued={vi.fn(async () => null)}
    />)
    // Same row: the notice is the record of a save that did not land, so a newer stored text must not swallow it.
    expect(screen.getByRole('status', { name: 'Queued message not changed' })).toBeInTheDocument()

    rerender(<ChatMessage
      msg={{ ...msg, id: 'q2', content: 'A different message in this slot.' }}
      isLastUserMessage={false}
      isStreaming={true}
      copied={false}
      onCopy={vi.fn()}
      onSend={vi.fn()}
      onResend={vi.fn()}
      onEditQueued={onEditQueued}
      onDeleteQueued={vi.fn(async () => null)}
    />)
    expect(screen.queryByRole('status', { name: 'Queued message not changed' })).not.toBeInTheDocument()
    expect(onEditQueued).toHaveBeenCalledTimes(1)
  })

  it('shows the new text after a successful edit, same rendering as before', async () => {
    // Verified premise: user bubbles render content as plain text (whitespace-pre-wrap), not markdown,
    // so what must hold after an edit is that the bubble re-renders the stored string, not a stale copy.
    const msg = queuedUserMessage()
    const { rerender } = render(
      <ChatMessage
        msg={msg}
        isLastUserMessage={false}
        isStreaming={true}
        copied={false}
        onCopy={vi.fn()}
        onSend={vi.fn()}
        onResend={vi.fn()}
        onEditQueued={vi.fn(async () => null)}
        onDeleteQueued={vi.fn(async () => null)}
      />,
    )
    rerender(
      <ChatMessage
        msg={{ ...msg, content: 'Please redo the release plan from the wiki.' }}
        isLastUserMessage={false}
        isStreaming={true}
        copied={false}
        onCopy={vi.fn()}
        onSend={vi.fn()}
        onResend={vi.fn()}
        onEditQueued={vi.fn(async () => null)}
        onDeleteQueued={vi.fn(async () => null)}
      />,
    )

    expect(screen.getByText('Please redo the release plan from the wiki.')).toBeInTheDocument()
    expect(screen.queryByText(/dates from the wiki/)).not.toBeInTheDocument()
  })
})

