import { useEffect, useId, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { Eye, EyeOff } from 'lucide-react'
import { AUTH_REQUIRED_EVENT } from '../api/client'

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? ''

/** Shows a sign-in screen instead of the app once the API reports that the access cookie is missing. */
export function AuthGate({ children }: { children: ReactNode }) {
  const [authRequired, setAuthRequired] = useState(false)

  useEffect(() => {
    const onAuthRequired = () => setAuthRequired(true)
    window.addEventListener(AUTH_REQUIRED_EVENT, onAuthRequired)
    return () => window.removeEventListener(AUTH_REQUIRED_EVENT, onAuthRequired)
  }, [])

  return authRequired ? <SignIn /> : children
}

function SignIn() {
  const [token, setToken] = useState('')
  const [revealed, setRevealed] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [keysFolder, setKeysFolder] = useState<string | null>(null)
  const fieldRef = useRef<HTMLInputElement>(null)
  const errorId = useId()
  const helpId = useId()

  useEffect(() => {
    let cancelled = false
    fetch(`${API_BASE}/auth/info`)
      .then((response) => (response.ok ? response.json() : null))
      .then((info: { keysFolder?: string | null } | null) => {
        if (!cancelled) setKeysFolder(info?.keysFolder ?? null)
      })
      .catch(() => {})
    return () => {
      cancelled = true
    }
  }, [])

  const submit = async (event: FormEvent) => {
    event.preventDefault()
    if (busy || !token.trim()) return
    setBusy(true)
    setError(null)
    try {
      // The token travels in the body of a POST, never in a URL. On success the server sets the access cookie.
      const response = await fetch(`${API_BASE}/auth/login`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
        body: new URLSearchParams({ token: token.trim() }),
      })
      if (response.ok) {
        window.location.reload()
        return
      }
      setError(
        response.status === 429
          ? 'Too many attempts. Wait a minute, then try again.'
          : response.status === 400
            ? 'Signing in from another machine requires HTTPS.'
            : 'This access token is not valid. Check that you copied all of it.',
      )
    } catch {
      setError('Asterly could not be reached. Check that it is running, then try again.')
    } finally {
      setBusy(false)
      fieldRef.current?.focus()
    }
  }

  return (
    <main className="flex min-h-screen items-center justify-center bg-slate-50 p-4">
      <section className="w-full max-w-md space-y-3 rounded-xl border border-slate-200 bg-white p-6 shadow-xs">
        <h1 className="text-lg font-semibold text-slate-900">Sign-in required</h1>
        <p className="text-sm text-slate-600">
          Your Asterly session is missing or has expired. Open Asterly from the tray icon to sign in automatically, or paste
          the access token that protects this instance.
        </p>
        <form onSubmit={submit} className="space-y-2">
          <label htmlFor="access-token" className="block text-sm font-medium text-slate-900">
            Access token
          </label>
          <div className="flex gap-2">
            <input
              id="access-token"
              ref={fieldRef}
              name="token"
              type={revealed ? 'text' : 'password'}
              autoComplete="off"
              autoFocus
              value={token}
              onChange={(event) => setToken(event.target.value)}
              aria-invalid={error ? true : undefined}
              aria-describedby={error ? `${errorId} ${helpId}` : helpId}
              className="min-w-0 flex-1 rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900"
            />
            <button
              type="button"
              onClick={() => setRevealed((value) => !value)}
              aria-label={revealed ? 'Hide token' : 'Show token'}
              className="rounded-lg border border-slate-300 px-3 text-slate-700 hover:bg-slate-50"
            >
              {revealed ? <EyeOff aria-hidden className="h-4 w-4" /> : <Eye aria-hidden className="h-4 w-4" />}
            </button>
          </div>
          {error && (
            <p id={errorId} role="alert" className="text-sm font-medium text-red-700">
              {error}
            </p>
          )}
          <p id={helpId} className="text-xs text-slate-600">
            The token is the <code>access-token</code> file in the keys folder
            {keysFolder ? (
              <>
                : <code className="break-all">{keysFolder}</code>
              </>
            ) : (
              ', next to the database.'
            )}
          </p>
          <button
            type="submit"
            disabled={busy}
            className="inline-flex rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60"
          >
            Sign in
          </button>
        </form>
      </section>
    </main>
  )
}
