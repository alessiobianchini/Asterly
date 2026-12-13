import { describe, expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import { ChatMessage } from './ChatMessage'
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

