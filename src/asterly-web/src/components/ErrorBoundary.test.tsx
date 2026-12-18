import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { ErrorBoundary } from './ErrorBoundary'

describe('ErrorBoundary', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('remounts children when retrying so a recovered child can render', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})
    let shouldThrow = true

    function MaybeThrows() {
      if (shouldThrow) throw new Error('render failed')
      return <p>Recovered child</p>
    }

    render(
      <ErrorBoundary>
        <MaybeThrows />
      </ErrorBoundary>,
    )

    shouldThrow = false
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }))

    expect(screen.getByText('Recovered child')).toBeInTheDocument()
  })

  it('announces a repeated crash and provides keyboard-accessible home navigation', () => {
    vi.spyOn(console, 'error').mockImplementation(() => {})

    function AlwaysThrows(): never {
      throw new Error('render failed')
    }

    render(
      <ErrorBoundary>
        <AlwaysThrows />
      </ErrorBoundary>,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Try again' }))

    expect(screen.getByRole('alert')).toHaveTextContent(/crashed again/i)
    const homeLink = screen.getByRole('link', { name: /home/i })
    expect(homeLink).toHaveAttribute('href', '/')
    expect(homeLink.tabIndex).toBe(0)
    homeLink.focus()
    expect(homeLink).toHaveFocus()
  })
})
