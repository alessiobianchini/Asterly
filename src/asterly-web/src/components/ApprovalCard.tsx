import { useState } from 'react'
import { Check, ShieldAlert, X } from 'lucide-react'
import type { PendingApprovalResponse } from '../types/api'
import { BotAvatar } from './BotAvatar'

export interface ApprovalCardProps {
  approval: PendingApprovalResponse
  avatarIcon?: string | null
  avatarColor?: string | null
  onResolve: (approvalId: string, approved: boolean, comment: string | null) => Promise<void>
}

export function ApprovalCard({
  approval,
  avatarIcon,
  avatarColor,
  onResolve,
}: ApprovalCardProps) {
  const [comment, setComment] = useState('')
  const [isSubmitting, setIsSubmitting] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const isPending = approval.status === 'Pending'

  async function handleAction(approved: boolean) {
    setIsSubmitting(true)
    setError(null)
    try {
      const trimmedComment = comment.trim()
      await onResolve(approval.id, approved, trimmedComment.length > 0 ? trimmedComment : null)
    } catch (err: unknown) {
      setError(err instanceof Error ? err.message : 'Failed to resolve approval.')
    } finally {
      setIsSubmitting(false)
    }
  }

  return (
    <div id={`approval-${approval.id}`} role="group" aria-label={`Approval request from ${approval.botName}`} tabIndex={-1} className="rounded-xl border border-amber-300 bg-amber-50/80 p-4 shadow-xs">
      <div className="flex items-start justify-between gap-3">
        <div className="flex items-center gap-2.5">
          <BotAvatar
            name={approval.botName}
            avatarIcon={avatarIcon}
            avatarColor={avatarColor}
            size="md"
          />
          <div>
            <div className="flex items-center gap-1.5 text-xs font-medium text-amber-900">
              <ShieldAlert className="h-3.5 w-3.5 text-amber-600" />
              <span>{approval.botName} requests approval</span>
            </div>
            <h3 className="text-sm font-semibold text-slate-900">{approval.title}</h3>
          </div>
        </div>

        <span
          className={`rounded-full px-2.5 py-0.5 text-xs font-medium ${
            approval.status === 'Approved'
              ? 'bg-emerald-100 text-emerald-800'
              : approval.status === 'Rejected'
                ? 'bg-rose-100 text-rose-800'
                : 'bg-amber-200 text-amber-900'
          }`}
        >
          {approval.status}
        </span>
      </div>

      <div className="mt-3 space-y-1.5 text-xs text-slate-700">
        <div>
          <span className="font-semibold text-slate-900">Details: </span>
          <pre className="mt-1 max-h-64 overflow-auto whitespace-pre-wrap break-words rounded-md bg-white/60 p-2 font-mono text-xs text-slate-800">
            {approval.rationale}
          </pre>
        </div>
        <div>
          <span className="font-semibold text-slate-900">Impact: </span>
          <span>{approval.impact}</span>
        </div>
        {approval.comment && !isPending && (
          <div>
            <span className="font-semibold text-slate-900">Comment: </span>
            <span>{approval.comment}</span>
          </div>
        )}
      </div>

      {error && <p role="alert" className="mt-2 text-xs text-rose-700">{error}</p>}

      {isPending && (
        <div className="mt-3 space-y-2 border-t border-amber-200 pt-3">
          <input
            type="text"
            aria-label={`Comment on ${approval.title}`}
            value={comment}
            onChange={(e) => setComment(e.target.value)}
            placeholder="Optional comment..."
            disabled={isSubmitting}
            className="w-full rounded-lg border border-amber-200 bg-white px-3 py-1.5 text-xs text-slate-900 placeholder:text-slate-400 focus:border-amber-500 focus:outline-none"
          />
          <div className="flex items-center gap-2">
            <button
              type="button"
              disabled={isSubmitting}
              aria-label={`Approve: ${approval.title}`}
              onClick={() => handleAction(true)}
              className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-emerald-700 disabled:opacity-50"
            >
              <Check className="h-3.5 w-3.5" />
              Approve
            </button>
            <button
              type="button"
              disabled={isSubmitting}
              aria-label={`Reject: ${approval.title}`}
              onClick={() => handleAction(false)}
              className="inline-flex items-center gap-1.5 rounded-lg bg-rose-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-rose-700 disabled:opacity-50"
            >
              <X className="h-3.5 w-3.5" />
              Reject
            </button>
          </div>
        </div>
      )}
    </div>
  )
}
