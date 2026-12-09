import { useState, type ReactNode } from 'react'
import { COLLAPSE_CHAR_THRESHOLD, COLLAPSE_LINE_THRESHOLD } from '../chatLimits'

/** Collapses a very long message behind an accessible Show more button; short ones render untouched. */
export function CollapsibleMessage({ text, children }: { text: string; children: ReactNode }) {
  const [expanded, setExpanded] = useState(false)
  const isLong = text.length > COLLAPSE_CHAR_THRESHOLD || text.split('\n').length > COLLAPSE_LINE_THRESHOLD
  if (!isLong) return <>{children}</>

  return (
    <div>
      <div className={expanded ? undefined : 'max-h-64 overflow-hidden'}>{children}</div>
      <button
        type="button"
        aria-expanded={expanded}
        onClick={() => setExpanded((open) => !open)}
        className="mt-1.5 text-xs font-medium underline"
      >
        {expanded ? 'Show less' : 'Show more'}
      </button>
    </div>
  )
}
