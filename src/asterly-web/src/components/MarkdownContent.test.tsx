import { describe, expect, it, vi } from 'vitest'
import { render } from '@testing-library/react'
import { MarkdownContent } from './MarkdownContent'

describe('MarkdownContent', () => {
  it('does not parse again when the parent re-renders with the same content', () => {
    const { rerender } = render(<MarkdownContent content={'# Title\nbody'} />)
    const split = vi.spyOn(String.prototype, 'split')
    try {
      rerender(<MarkdownContent content={'# Title\nbody'} />)
      expect(split).not.toHaveBeenCalled()
      rerender(<MarkdownContent content={'# Title\nbody changed'} />)
      expect(split).toHaveBeenCalled()
    } finally {
      split.mockRestore()
    }
  })
})
