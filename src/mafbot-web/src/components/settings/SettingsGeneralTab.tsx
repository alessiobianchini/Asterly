import { useEffect, useState } from 'react'
import { fetchAppSettings, updateAppSettings } from '../../api/client'

export function SettingsGeneralTab() {
  const [keepAwake, setKeepAwake] = useState<boolean | null>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    fetchAppSettings()
      .then((s) => { if (!cancelled) setKeepAwake(s.keepAwakeEnabled) })
      .catch(() => { if (!cancelled) setError('Failed to load general settings.') })
    return () => { cancelled = true }
  }, [])

  async function toggle(enabled: boolean) {
    setError(null)
    const previous = keepAwake
    setKeepAwake(enabled)
    try {
      await updateAppSettings({ keepAwakeEnabled: enabled })
    } catch {
      setKeepAwake(previous)
      setError('Failed to save the keep-awake setting.')
    }
  }

  return (
    <section className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
      <h2 className="text-lg font-semibold text-slate-900">General</h2>
      <label className="mt-4 flex items-start gap-3 text-sm">
        <input
          type="checkbox"
          className="mt-0.5 h-4 w-4"
          checked={keepAwake ?? false}
          disabled={keepAwake === null}
          onChange={(e) => void toggle(e.target.checked)}
        />
        <span>
          <span className="font-medium text-slate-800">Keep Windows awake</span>
          <span className="block text-slate-500">
            Prevents sleep and the lock screen while the Asterly desktop app is running. Has no effect in the browser-only dev setup.
          </span>
        </span>
      </label>
      {error && <p role="alert" className="mt-3 text-sm text-red-700">{error}</p>}
    </section>
  )
}
