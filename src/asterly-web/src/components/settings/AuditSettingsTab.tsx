import { useState } from 'react'
import { Download } from 'lucide-react'
import { exportAuditLog, type AuditExportFilters } from '../../api/client'

export function AuditSettingsTab() {
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [actor, setActor] = useState('')
  const [busy, setBusy] = useState<AuditExportFilters['format'] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  const rangeInvalid = from !== '' && to !== '' && from > to

  async function download(format: AuditExportFilters['format']) {
    setError(null)
    setNotice(null)
    setBusy(format)
    try {
      const blob = await exportAuditLog({ format, from, to, actor })
      const url = URL.createObjectURL(blob)
      const a = document.createElement('a')
      a.href = url
      a.download = `asterly-audit-${new Date().toISOString().slice(0, 10)}.${format}`
      a.click()
      URL.revokeObjectURL(url)
      setNotice(`Exported the audit log as ${format.toUpperCase()}.`)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to export the audit log.')
    } finally {
      setBusy(null)
    }
  }

  const inputClass =
    'mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900'

  return (
    <section aria-labelledby="settings-audit-heading" className="space-y-4 rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
      <div>
        <h2 id="settings-audit-heading" className="text-lg font-semibold text-slate-900">Audit</h2>
        <p className="text-sm text-slate-500">
          Export the append-only audit trail (approvals, tool calls, configuration changes) for compliance review.
          Secrets are redacted. Leave the filters empty to export everything. Entries made with a device token carry
          the device label in the <code>deviceLabel</code> column; empty means the owner token, background work, or an
          entry from before device tokens existed.
        </p>
      </div>
      <div className="grid gap-4 sm:grid-cols-3">
        <label className="block text-sm font-medium text-slate-700">
          From
          <input type="date" value={from} max={to || undefined} onChange={(e) => setFrom(e.target.value)} className={inputClass} />
        </label>
        <label className="block text-sm font-medium text-slate-700">
          To
          <input type="date" value={to} min={from || undefined} onChange={(e) => setTo(e.target.value)} className={inputClass} />
        </label>
        <div className="block text-sm font-medium text-slate-700">
          <label htmlFor="settings-audit-actor">Actor</label>
          <input
            id="settings-audit-actor"
            type="text"
            value={actor}
            placeholder="system, or blank"
            aria-describedby="settings-audit-actor-hint"
            onChange={(e) => setActor(e.target.value)}
            className={inputClass}
          />
          {/* ADR 0013: one local user, so no UI may imply per-person attribution. The backend compares this
              value exactly (AuditEndpoints.cs:70) against a column that only ever holds null or 'system'
              (AuditLog.cs:13, :22) — a user name here would silently export zero rows. */}
          <p id="settings-audit-actor-hint" className="mt-1 text-xs font-normal text-slate-500">
            Matches entries recorded by the system automation; blank exports every entry. Asterly is one local
            user, so it does not filter by person.
          </p>
        </div>
      </div>
      {rangeInvalid && <p role="alert" className="text-sm text-red-700">The start date must not be after the end date.</p>}
      <div className="flex flex-wrap gap-2">
        {(['csv', 'json'] as const).map((format) => (
          <button
            key={format}
            type="button"
            disabled={busy !== null || rangeInvalid}
            onClick={() => void download(format)}
            className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm font-medium text-slate-800 hover:bg-slate-50 disabled:cursor-not-allowed disabled:opacity-50"
          >
            <Download className="h-4 w-4" aria-hidden="true" />
            {busy === format ? 'Exporting...' : `Export ${format.toUpperCase()}`}
          </button>
        ))}
      </div>
      {error && <p role="alert" className="text-sm text-red-700">{error}</p>}
      {notice && <p role="status" className="text-sm text-emerald-800">{notice}</p>}
    </section>
  )
}
