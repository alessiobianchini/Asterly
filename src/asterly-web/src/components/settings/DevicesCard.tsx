import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { Check, Copy, Loader2 } from 'lucide-react'
import { createDeviceToken, fetchCredential, fetchDeviceTokens, revokeDeviceToken } from '../../api/client'
import type { CredentialInfo, DeviceTokenInfo } from '../../types/api'
import { useConfirm } from '../ui/ConfirmDialog/useConfirm'

const MAX_LABEL = 64

const EXPIRY_CHOICES = [
  { value: 'never', label: 'No expiry', days: null },
  { value: '30', label: '30 days', days: 30 },
  { value: '90', label: '90 days', days: 90 },
  { value: '365', label: '1 year', days: 365 },
] as const

const STATUS_CLASS: Record<DeviceTokenInfo['status'], string> = {
  active: 'bg-emerald-50 text-emerald-800',
  expired: 'bg-amber-50 text-amber-900',
  revoked: 'bg-slate-100 text-slate-700',
}

function formatDate(value: string | null) {
  return value ? new Date(value).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }) : null
}

function message(err: unknown, fallback: string) {
  return err instanceof Error && err.message ? err.message : fallback
}

/**
 * Per-device access tokens (issue 1007, decision 0024). Lives in General: it is an install-wide access setting, and a
 * card there adds no tab. A label names a device, never a verified person, and a device token still gives full use of
 * the app, so the copy says so instead of implying isolation.
 */
export function DevicesCard() {
  const confirm = useConfirm()
  const headingId = useId()
  const [credential, setCredential] = useState<CredentialInfo | null>(null)
  const [tokens, setTokens] = useState<DeviceTokenInfo[] | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [label, setLabel] = useState('')
  const [expiry, setExpiry] = useState<(typeof EXPIRY_CHOICES)[number]['value']>('never')
  const [creating, setCreating] = useState(false)
  const [createError, setCreateError] = useState<string | null>(null)
  const [created, setCreated] = useState<{ label: string; token: string } | null>(null)
  const [copied, setCopied] = useState(false)
  const [copyError, setCopyError] = useState<string | null>(null)
  const timerRef = useRef<number | null>(null)

  const load = useCallback(async () => {
    setLoadError(null)
    try {
      const current = await fetchCredential()
      setCredential(current)
      if (current?.kind === 'device') {
        setTokens(null)
        return
      }

      const list = await fetchDeviceTokens()
      setTokens(Array.isArray(list) ? list : [])
    } catch (err) {
      setLoadError(message(err, 'Could not load the device tokens.'))
    }
  }, [])

  useEffect(() => {
    // eslint-disable-next-line react-hooks/set-state-in-effect -- initial fetch on mount
    void load()
    return () => {
      if (timerRef.current !== null) window.clearTimeout(timerRef.current)
    }
  }, [load])

  async function create(event: React.FormEvent) {
    event.preventDefault()
    const trimmed = label.trim()
    if (creating || !trimmed) return
    setCreating(true)
    setCreateError(null)
    try {
      const days = EXPIRY_CHOICES.find((choice) => choice.value === expiry)?.days ?? null
      const expiresAt = days === null ? null : new Date(Date.now() + days * 86_400_000).toISOString()
      const result = await createDeviceToken(trimmed, expiresAt)
      setCreated({ label: result.info.label, token: result.token })
      setCopied(false)
      setCopyError(null)
      setLabel('')
      await load()
    } catch (err) {
      setCreateError(message(err, 'Could not create the device token.'))
    } finally {
      setCreating(false)
    }
  }

  async function copy() {
    if (!created) return
    try {
      await navigator.clipboard.writeText(created.token)
      setCopied(true)
      setCopyError(null)
      if (timerRef.current !== null) window.clearTimeout(timerRef.current)
      timerRef.current = window.setTimeout(() => setCopied(false), 2000)
    } catch {
      setCopyError('Could not copy to the clipboard. Select the token and copy it by hand.')
    }
  }

  async function revoke(token: DeviceTokenInfo) {
    await confirm({
      title: 'Revoke device token',
      message: `Revoke the token "${token.label}"? That device is signed out at once.`,
      details: [
        'Its browser sessions and open streams end. Other devices and the owner token are not affected.',
        'This cannot be undone: create a new token for the device if it needs access again.',
      ],
      confirmLabel: 'Revoke token',
      action: async () => {
        await revokeDeviceToken(token.id)
        await load()
      },
    })
  }

  const isDevice = credential?.kind === 'device'

  return (
    <section aria-labelledby={headingId} className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
      <h2 id={headingId} className="text-lg font-semibold text-slate-900">Devices</h2>
      <p className="mt-1 text-sm text-slate-500">
        Give each phone, laptop or browser its own access token, so one of them can be revoked without signing out the others.
        A label names a device, not a verified person. A device token gives full use of the app, including bots with a
        terminal, so it is not isolation from the owner.
      </p>
      <p className="mt-1 text-sm text-slate-500">
        Another machine can reach Asterly only when remote access is on (<code>Access:AllowRemote</code>, off by default);
        see the remote access section of the configuration guide.
      </p>

      {loadError ? (
        <div role="alert" className="mt-3 flex flex-wrap items-center gap-3 rounded-lg border border-red-200 bg-red-50 px-3 py-2 text-sm text-red-700">
          <span>{loadError}</span>
          <button type="button" onClick={() => void load()} className="rounded-md border border-red-300 bg-white px-2 py-1 text-xs font-medium text-red-800">
            Try again
          </button>
        </div>
      ) : null}

      {!credential && !loadError ? (
        <p aria-live="polite" className="mt-3 flex items-center gap-2 text-sm text-slate-500">
          <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />
          Loading devices…
        </p>
      ) : null}

      {isDevice ? (
        <p role="note" className="mt-3 rounded-lg bg-amber-50 px-3 py-2 text-sm text-amber-900">
          You are signed in with the device token <strong>{credential?.label}</strong>. A device token cannot create, list or revoke
          other tokens. Sign in with the owner token from the tray icon to manage devices.
        </p>
      ) : null}

      {credential && !isDevice ? (
        <>
          <form onSubmit={(event) => void create(event)} className="mt-4 grid gap-3 sm:grid-cols-[1fr_auto_auto] sm:items-end">
            <div>
              <label htmlFor={`${headingId}-label`} className="block text-sm font-medium text-slate-700">Device label</label>
              <input
                id={`${headingId}-label`}
                type="text"
                value={label}
                maxLength={MAX_LABEL}
                required
                placeholder="Office laptop"
                aria-describedby={`${headingId}-label-hint`}
                onChange={(event) => setLabel(event.target.value)}
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900"
              />
              <p id={`${headingId}-label-hint`} className="mt-1 text-xs text-slate-500">
                Letters, digits, spaces and basic punctuation, up to {MAX_LABEL} characters. It appears in the audit log.
              </p>
            </div>
            <div>
              <label htmlFor={`${headingId}-expiry`} className="block text-sm font-medium text-slate-700">Expires</label>
              <select
                id={`${headingId}-expiry`}
                value={expiry}
                onChange={(event) => setExpiry(event.target.value as typeof expiry)}
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900"
              >
                {EXPIRY_CHOICES.map((choice) => (
                  <option key={choice.value} value={choice.value}>{choice.label}</option>
                ))}
              </select>
            </div>
            <button
              type="submit"
              disabled={creating || !label.trim()}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:cursor-not-allowed disabled:opacity-60"
            >
              {creating ? 'Creating…' : 'Create token'}
            </button>
          </form>
          {createError ? <p role="alert" className="mt-2 text-sm text-red-700">{createError}</p> : null}

          {created ? (
            <div role="region" aria-label="New device token" className="mt-4 rounded-lg border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900">
              <p className="font-medium">Copy the token for “{created.label}” now. It is shown only once and cannot be recovered.</p>
              <div className="mt-2 flex flex-wrap items-center gap-2">
                <input
                  readOnly
                  aria-label="Device token"
                  value={created.token}
                  onFocus={(event) => event.currentTarget.select()}
                  className="w-full min-w-0 rounded-md border border-amber-300 sm:w-auto sm:flex-1 bg-white px-2 py-1.5 font-mono text-xs text-slate-900"
                />
                <button
                  type="button"
                  onClick={() => void copy()}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-amber-400 bg-white px-3 py-1.5 text-xs font-medium text-slate-800"
                >
                  {copied ? <Check className="h-3.5 w-3.5" aria-hidden="true" /> : <Copy className="h-3.5 w-3.5" aria-hidden="true" />}
                  <span aria-live="polite">{copied ? 'Copied' : 'Copy token'}</span>
                </button>
                <button
                  type="button"
                  onClick={() => setCreated(null)}
                  className="rounded-lg border border-amber-400 bg-white px-3 py-1.5 text-xs font-medium text-slate-800"
                >
                  I copied it
                </button>
              </div>
              {copyError ? <p role="alert" className="mt-2 text-red-700">{copyError}</p> : null}
            </div>
          ) : null}

          {tokens === null && !loadError ? (
            <p aria-live="polite" className="mt-4 flex items-center gap-2 text-sm text-slate-500">
              <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />
              Loading devices…
            </p>
          ) : null}
          {tokens && tokens.length === 0 ? (
            <p className="mt-4 text-sm text-slate-500">No device tokens yet. Create one to sign in from another device.</p>
          ) : null}
          {tokens && tokens.length > 0 ? (
            <ul aria-label="Device tokens" className="mt-4 divide-y divide-slate-100 rounded-lg border border-slate-200">
              {tokens.map((token) => (
                <li key={token.id} className="flex flex-wrap items-start justify-between gap-3 p-3">
                  <div className="min-w-0">
                    <p className="flex flex-wrap items-center gap-2 text-sm font-medium text-slate-900">
                      <span className="break-all">{token.label}</span>
                      <span className={`rounded-full px-2 py-0.5 text-xs font-medium ${STATUS_CLASS[token.status]}`}>{token.status}</span>
                    </p>
                    <dl className="mt-1 grid grid-cols-[max-content_1fr] gap-x-3 gap-y-0.5 text-xs text-slate-500">
                      <dt>Created</dt>
                      <dd>{formatDate(token.createdAt)}</dd>
                      <dt>Last used</dt>
                      <dd>{formatDate(token.lastUsedAt) ?? 'Never'}</dd>
                      <dt>Expires</dt>
                      <dd>{formatDate(token.expiresAt) ?? 'Never'}</dd>
                      {token.revokedAt ? (
                        <>
                          <dt>Revoked</dt>
                          <dd>{formatDate(token.revokedAt)}</dd>
                        </>
                      ) : null}
                    </dl>
                  </div>
                  {token.status !== 'revoked' || !token.revokedAt ? (
                    <button
                      type="button"
                      onClick={() => void revoke(token)}
                      aria-label={`Revoke token ${token.label}`}
                      className="rounded-lg border border-red-300 bg-white px-3 py-1.5 text-xs font-medium text-red-700 hover:bg-red-50"
                    >
                      Revoke
                    </button>
                  ) : null}
                </li>
              ))}
            </ul>
          ) : null}
        </>
      ) : null}
    </section>
  )
}
