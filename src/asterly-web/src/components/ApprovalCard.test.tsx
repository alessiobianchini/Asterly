import { describe, it, expect, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { ApprovalCard } from './ApprovalCard'
import type { PendingApprovalResponse } from '../types/api'

function makeApproval(overrides: Partial<PendingApprovalResponse> = {}): PendingApprovalResponse {
  return {
    id: 'approval-1',
    chatRoomId: 'room-1',
    botDefinitionId: 'bot-1',
    botName: 'ProductOwner',
    title: 'Approve github_create_issue (ProductOwner)',
    rationale: '{\n  "title": "Issue A & B",\n  "body": "Full details"\n}',
    impact: 'Executes tool github_create_issue.',
    status: 'Pending',
    comment: null,
    createdAt: '2026-11-30T10:00:00Z',
    resolvedAt: null,
    ...overrides,
  }
}

describe('ApprovalCard', () => {
  it('shows the full tool arguments (title and body) before approving', () => {
    render(<ApprovalCard approval={makeApproval()} onResolve={vi.fn()} />)

    expect(screen.getByText(/Issue A & B/)).toBeInTheDocument()
    expect(screen.getByText(/Full details/)).toBeInTheDocument()
  })

  it('calls onResolve with the decision and trimmed comment', async () => {
    const onResolve = vi.fn().mockResolvedValue(undefined)
    render(<ApprovalCard approval={makeApproval()} onResolve={onResolve} />)

    fireEvent.click(screen.getByRole('button', { name: /^approve:/i }))

    await waitFor(() => expect(onResolve).toHaveBeenCalledWith('approval-1', true, null))
  })

  it('shows an expired approval as read-only', () => {
    render(<ApprovalCard approval={makeApproval({ status: 'Expired' })} onResolve={vi.fn()} />)

    expect(screen.getByText('Expired')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /approve/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /reject/i })).not.toBeInTheDocument()
  })

  it('hides the action buttons once the approval is resolved', () => {
    render(
      <ApprovalCard approval={makeApproval({ status: 'Approved' })} onResolve={vi.fn()} />,
    )

    expect(screen.queryByRole('button', { name: /approve/i })).not.toBeInTheDocument()
  })
  it('gives each card its own Approve and Reject names so several pending approvals can be told apart', () => {
    render(
      <>
        <ApprovalCard approval={makeApproval({ id: 'a1', title: 'Approve terminal_exec (Developer)', botName: 'Developer' })} onResolve={vi.fn()} />
        <ApprovalCard approval={makeApproval({ id: 'a2', title: 'Approve github_comment (Tester)', botName: 'Tester' })} onResolve={vi.fn()} />
      </>,
    )

    const names = screen.getAllByRole('button', { name: /^(approve|reject)/i }).map((b) => b.getAttribute('aria-label'))
    expect(new Set(names).size).toBe(4)
    expect(screen.getByRole('button', { name: /^Approve.*terminal_exec/ })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Reject.*github_comment/ })).toBeInTheDocument()
  })
})
