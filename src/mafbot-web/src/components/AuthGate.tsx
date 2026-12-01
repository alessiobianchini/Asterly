import { useEffect, useState, type ReactNode } from 'react'
import { AUTH_REQUIRED_EVENT } from '../api/client'

/** Shows a sign-in screen instead of the app once the API reports that the access cookie is missing. */
export function AuthGate({ children }: { children: ReactNode }) {
  const [authRequired, setAuthRequired] = useState(false)

  useEffect(() => {
    const onAuthRequired = () => setAuthRequired(true)
    window.addEventListener(AUTH_REQUIRED_EVENT, onAuthRequired)
    return () => window.removeEventListener(AUTH_REQUIRED_EVENT, onAuthRequired)
  }, [])

  if (!authRequired) {
    return children
  }

  return (
    <main className="flex min-h-screen items-center justify-center bg-slate-50 p-4">
      <section className="w-full max-w-md space-y-3 rounded-xl border border-slate-200 bg-white p-6 shadow-xs">
        <h1 className="text-lg font-semibold text-slate-900">Sign-in required</h1>
        <p className="text-sm text-slate-600">
          Your Asterly session is missing or has expired. Open Asterly from the tray icon to sign in automatically, or sign
          in with the access token stored next to the database.
        </p>
        <a
          href="/auth/login"
          className="inline-flex rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700"
        >
          Sign in
        </a>
      </section>
    </main>
  )
}
