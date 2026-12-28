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

// Issue 994 (CodeQL js/xss-through-dom): the anchor must render the value that was validated, not the raw
// markdown text, so a parser-level difference cannot reintroduce a scripting URL.
function anchorOf(content: string): HTMLAnchorElement | null {
  const { container } = render(<MarkdownContent content={content} />)
  return container.querySelector('a')
}

describe('MarkdownContent links', () => {
  it('renders an http(s) link', () => {
    expect(anchorOf('[docs](https://example.com/a?b=1#c)')?.getAttribute('href')).toBe(
      'https://example.com/a?b=1#c',
    )
  })

  it.each([
    ['javascript', '[x](javascript:alert(1))'],
    ['mixed-case javascript', '[x](JaVaScRiPt:alert(1))'],
    ['javascript with a control character inside the scheme', '[x](java\tscript:alert(1))'],
    ['javascript padded with spaces', '[x](   javascript:alert(1)   )'],
    ['data', '[x](data:text/html,hello)'],
    ['vbscript', '[x](vbscript:msgbox(1))'],
    ['relative path', '[x](./notes/page)'],
    ['root-relative path', '[x](/wiki/page)'],
    ['scheme-less host', '[x](example.com/page)'],
    // The URL parser silently deletes tabs and carriage returns, so a host containing one parses to a
    // different origin than the text that was written. The guard rejects them instead of guessing.
    ['tab inside the host', '[x](http://exa\tmple.com/a)'],
    ['carriage return inside the host', '[x](https://example.com\r/a)'],
    // DEL and NUL are not deleted by the parser: DEL is percent-encoded into a different path, NUL fails
    // the host parse. Both must fall through rather than reach href.
    ['DEL inside the path', '[x](https://example.com/a\x7fb)'],
    ['NUL inside the host', '[x](http://exa\x00mple.com/a)'],
    // Credentials survive a protocol check but let model-authored text point at a host the label hides.
    ['credentials in the url', '[x](http://user:pass@evil.com/)'],
  ])('does not turn %s into a link', (_name, content) => {
    expect(anchorOf(content)).toBeNull()
  })

  it('keeps unsafe link syntax visible as plain text', () => {
    const { container } = render(<MarkdownContent content={'[x](javascript:alert(1))'} />)
    expect(container.textContent).toBe('[x](javascript:alert(1))')
  })

  it('renders the normalised url, so the href is the value that was checked', () => {
    // The host is case-normalised by the parser; the attribute must show the normalised value the protocol
    // check actually inspected, never the raw markdown text.
    expect(anchorOf('[x](http://EXAMPLE.com/a)')?.getAttribute('href')).toBe('http://example.com/a')
  })

  it('does not render a link whose host hides a control character', () => {
    // Guards the reject-before-parse rule above: the raw text must not reach href even normalised.
    const { container } = render(<MarkdownContent content={'[x](http://exa\tmple.com/a)'} />)
    expect(container.querySelector('a')).toBeNull()
    expect(container.textContent).toBe('[x](http://exa\tmple.com/a)')
  })

  it('keeps the safety attributes on every rendered link', () => {
    const anchor = anchorOf('[x](https://example.com/)')
    expect(anchor?.getAttribute('rel')).toBe('noopener noreferrer')
    expect(anchor?.getAttribute('target')).toBe('_blank')
  })
})
