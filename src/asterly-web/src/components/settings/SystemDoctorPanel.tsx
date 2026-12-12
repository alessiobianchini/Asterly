import { useState } from 'react'
import { CircleCheck, CircleX, Download, Loader2, Stethoscope, TriangleAlert, type LucideIcon } from 'lucide-react'
import { downloadSupportBundle, fetchSystemDoctor } from '../../api/client'
import type { SystemDoctorReport, SystemDoctorStatus } from '../../types/api'

const STATUS_STYLE: Record<SystemDoctorStatus, { Icon: LucideIcon; className: string }> = {
  ok: { Icon: CircleCheck, className: 'text-emerald-600' },
  warn: { Icon: TriangleAlert, className: 'text-amber-600' },
  error: { Icon: CircleX, className: 'text-red-600' },
}

function summarize(report: SystemDoctorReport): string {
  const errors = report.checks.filter((c) => c.status === 'error').length
  const warnings = report.checks.filter((c) => c.status === 'warn').length
  if (errors === 0 && warnings === 0) return `All checks passed (${report.checks.length}).`
  return `${errors} error${errors === 1 ? '' : 's'}, ${warnings} warning${warnings === 1 ? '' : 's'}.`
}

/** On-demand system diagnostics (GET /api/system/doctor): database, keyring, LLM endpoints, plugins, workspaces. */
export function SystemDoctorPanel() {
  const [report, setReport] = useState<SystemDoctorReport | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [isRunning, setIsRunning] = useState(false)
  const [isBundling, setIsBundling] = useState(false)

  async function run() {
    setIsRunning(true)
    setError(null)
    try {
      setReport(await fetchSystemDoctor())
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Diagnostics failed.')
    } finally {
      setIsRunning(false)
    }
  }

  async function saveSupportBundle() {
    setIsBundling(true)
    setError(null)
    try {
      const url = URL.createObjectURL(await downloadSupportBundle())
      const a = document.createElement('a')
      a.href = url
      a.download = `asterly-support-${new Date().toISOString().slice(0, 10)}.zip`
      a.click()
      URL.revokeObjectURL(url)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Could not create the support bundle.')
    } finally {
      setIsBundling(false)
    }
  }

  const overall = report ? STATUS_STYLE[report.status] : null

  return (
    <section
      aria-labelledby="system-doctor-heading"
      aria-busy={isRunning}
      className="mb-6 rounded-xl border border-slate-200 bg-white p-4"
    >
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
          <Stethoscope className="h-4 w-4 shrink-0 text-slate-500" aria-hidden="true" />
          <h2 id="system-doctor-heading" className="whitespace-nowrap text-sm font-semibold text-slate-900">
            System diagnostics
          </h2>
          {report && overall ? (
            <span className={`inline-flex items-center gap-1 text-xs font-medium ${overall.className}`}>
              <overall.Icon className="h-3.5 w-3.5" aria-hidden="true" />
              {summarize(report)}
            </span>
          ) : (
            <span className="text-xs text-slate-500">Check the database, keys, LLM endpoints, plugins and room workspaces.</span>
          )}
        </div>
        <button
          type="button"
          onClick={() => void run()}
          disabled={isRunning}
          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
        >
          {isRunning ? <Loader2 className="h-3.5 w-3.5 animate-spin" aria-hidden="true" /> : null}
          {isRunning ? 'Running…' : report ? 'Run again' : 'Run diagnostics'}
        </button>
      </div>

      <div className="mt-3 flex flex-wrap items-center gap-3 border-t border-slate-100 pt-3">
        <button
          type="button"
          onClick={() => void saveSupportBundle()}
          disabled={isBundling}
          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
        >
          <Download className="h-3.5 w-3.5" aria-hidden="true" />
          {isBundling ? 'Preparing…' : 'Download support bundle'}
        </button>
        <span className="text-xs text-slate-500">
          Version, environment, the diagnostics above and recent logs with secrets removed. No chat messages, database or keys.
        </span>
      </div>

      {report ? (
        <p className="mt-2 text-xs text-slate-500">
          Last run <time dateTime={report.checkedAt}>{new Date(report.checkedAt).toLocaleString()}</time>
        </p>
      ) : null}

      {error ? (
        <p role="alert" className="mt-3 rounded-lg border border-red-200 bg-red-50 px-3 py-2 text-xs text-red-700">
          {error}
        </p>
      ) : null}

      {report ? (
        <ul aria-label="Diagnostic checks" className="mt-3 divide-y divide-slate-100">
          {report.checks.map((check) => {
            const { Icon, className } = STATUS_STYLE[check.status]
            return (
              <li key={check.id} className="flex items-start gap-2 py-2 text-xs">
                <Icon className={`mt-0.5 h-3.5 w-3.5 shrink-0 ${className}`} role="img" aria-label={check.status} />
                <span className="w-40 shrink-0 truncate font-medium text-slate-800" title={check.name}>
                  {check.name}
                </span>
                <span className="min-w-0 text-slate-600">{check.message}</span>
              </li>
            )
          })}
        </ul>
      ) : null}
    </section>
  )
}
