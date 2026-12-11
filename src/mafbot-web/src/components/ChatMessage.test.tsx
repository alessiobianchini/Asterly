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
