import { describe, expect, it } from 'vitest'
import { act, render, screen } from '@testing-library/react'
import { AuthGate } from './AuthGate'
import { AUTH_REQUIRED_EVENT } from '../api/client'

describe('AuthGate', () => {
  it('replaces the app with a sign-in screen when the API asks for authentication', () => {
    render(
      <AuthGate>
        <p>workspace</p>
      </AuthGate>,
    )
    expect(screen.getByText('workspace')).toBeInTheDocument()

    act(() => {
      window.dispatchEvent(new Event(AUTH_REQUIRED_EVENT))
    })

    expect(screen.queryByText('workspace')).not.toBeInTheDocument()
    expect(screen.getByRole('heading', { name: /sign-in required/i })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /sign in/i })).toHaveAttribute('href', '/auth/login')
  })
})
