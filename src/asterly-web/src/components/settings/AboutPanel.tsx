import { useCallback, useEffect, useRef, useState } from 'react'
import { Check, Copy, ExternalLink, Info, Loader2 } from 'lucide-react'
import { fetchSystemAbout } from '../../api/client'
import type { SystemAbout } from '../../types/api'

const REPO = 'https://github.com/alessiobianchini/Asterly'

const LINKS = [
  { label: 'Documentation', href: `${REPO}/blob/main/docs/README.md` },
  { label: 'Release notes', href: `${REPO}/releases` },
  { label: 'Report an issue', href: `${REPO}/issues` },
  { label: 'Security policy', href: `${REPO}/security/policy` },
]

const BUTTON_CLASS =
  'inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50'

/** Version, commit and licence of the running build (GET /api/system/about), plus where to get help. */
export function AboutPanel() {
  const [about, setAbout] = useState<SystemAbout | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [copied, setCopied] = useState(false)
  const timerRef = useRef<number | null>(null)

  const load = useCallback(async () => {
    setError(null)
    try {
      setAbout(await fetchSystemAbout())
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not load version information.')
    }
  }, [])

  useEffect(() => {
    // eslint-disable-next-line react-hooks/set-state-in-effect -- initial fetch on mount
    void load()
    return () => {
      if (timerRef.current !== null) window.clearTimeout(timerRef.current)
    }
  }, [load])

  const shortCommit = about?.commit?.slice(0, 7) ?? null
  const summary = about
    ? `${about.name} ${about.version}${shortCommit ? ` (commit ${shortCommit})` : ''}, ${about.license} licence`
    : ''

  async function copy() {
    try {
      await navigator.clipboard.writeText(summary)
      setCopied(true)
      if (timerRef.current !== null) window.clearTimeout(timerRef.current)
      timerRef.current = window.setTimeout(() => setCopied(false), 1500)
    } catch {
      setError('Could not copy to the clipboard.')
    }
  }

  return (
    <section aria-labelledby="about-heading" className="mb-6 rounded-xl border border-slate-200 bg-white p-4">
      <div className="flex items-center gap-2">
        <Info className="h-4 w-4 shrink-0 text-slate-500" aria-hidden="true" />
        <h2 id="about-heading" className="text-sm font-semibold text-slate-900">
          About Asterly
        </h2>
      </div>

      {error ? (
        <div role="alert" className="mt-3 flex flex-wrap items-center gap-3 rounded-lg border border-red-200 bg-red-50 px-3 py-2 text-xs text-red-700">
          <span>{error}</span>
          <button type="button" onClick={() => void load()} className={BUTTON_CLASS}>
            Try again
          </button>
        </div>
      ) : null}

      {!about && !error ? (
        <p role="status" className="mt-3 flex items-center gap-2 text-xs text-slate-500">
          <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
          Loading version information…
        </p>
      ) : null}

      {about ? (
        <>
          <dl className="mt-3 grid grid-cols-[max-content_1fr] gap-x-4 gap-y-1 text-xs">
            <dt className="text-slate-500">Version</dt>
            <dd className="font-mono text-slate-800">{about.version}</dd>
            {shortCommit ? (
              <>
                <dt className="text-slate-500">Commit</dt>
                <dd className="font-mono text-slate-800">{shortCommit}</dd>
              </>
            ) : null}
            <dt className="text-slate-500">Licence</dt>
            <dd className="text-slate-800">{about.license}</dd>
          </dl>
          <div className="mt-3">
            <button type="button" onClick={() => void copy()} className={BUTTON_CLASS}>
              {copied ? <Check className="h-3.5 w-3.5" aria-hidden="true" /> : <Copy className="h-3.5 w-3.5" aria-hidden="true" />}
              <span aria-live="polite">{copied ? 'Copied' : 'Copy version info'}</span>
            </button>
          </div>
        </>
      ) : null}

      <ul aria-label="Help and project links" className="mt-3 flex flex-wrap gap-x-4 gap-y-2 border-t border-slate-100 pt-3 text-xs">
        {LINKS.map((link) => (
          <li key={link.href}>
            <a
              href={link.href}
              target="_blank"
              rel="noopener noreferrer"
              className="inline-flex items-center gap-1 font-medium text-indigo-600 underline-offset-2 hover:underline"
            >
              {link.label}
              <ExternalLink className="h-3 w-3" aria-hidden="true" />
              <span className="sr-only"> (opens in a new tab)</span>
            </a>
          </li>
        ))}
      </ul>
    </section>
  )
}
