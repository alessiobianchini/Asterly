import React, { useEffect, useState } from 'react'
import { CheckCircle2, Loader2, ShieldCheck, ShieldOff } from 'lucide-react'
import { fetchAppSettings, updateAppSettings } from '../../api/client'
import type { AppSetting } from '../../types/api'

interface Props {
  tenantId?: string
}

type SaveState = 'idle' | 'saving' | 'saved' | 'error'

const formatLabel = (key: string): string =>
  key
    .replace(/_/g, ' ')
    .replace(/\b\w/g, (c) => c.toUpperCase())
    .replace('Api', 'API')
    .replace('Url', 'URL')
    .replace('Json', ' JSON')

function SettingRow({
  setting,
  onChange,
}: {
  setting: AppSetting
  onChange: (value: string) => void
}) {
  return (
    <div className="flex items-center justify-between gap-4 rounded-lg px-3 py-2 transition hover:bg-slate-50">
      <label className="flex flex-1 cursor-pointer items-center gap-2 text-sm font-medium text-slate-700">
        <span>{formatLabel(setting.key)}</span>
      </label>
      <input
        type="text"
        value={setting.value}
        onChange={(e) => onChange(e.target.value)}
        className="w-48 rounded-md border border-slate-200 bg-white px-2 py-1 text-sm text-slate-800 placeholder-slate-400 transition focus:border-indigo-400 focus:outline-none focus:ring-2 focus:ring-indigo-100"
        aria-label={formatLabel(setting.key)}
      />
    </div>
  )
}

function KeepAwayToggle({ enabled, onChange }: { enabled: boolean; onChange: (v: boolean) => void }) {
  return (
    <button
      type="button"
      onClick={() => onChange(!enabled)}
      className={`inline-flex items-center gap-2 rounded-full px-3 py-1 text-xs font-semibold transition ${
        enabled
          ? 'bg-emerald-100 text-emerald-700 ring-1 ring-emerald-300'
          : 'bg-slate-100 text-slate-500 ring-1 ring-slate-200'
      }`}
      aria-pressed={enabled}
      title={
        enabled
          ? 'Disabilita previsione sonno: l\'app manterrà il sistema attivo'
          : 'Abilita previsione sonno: Windows non andrà in standby mentre MAFBot è in esecuzione'
      }
    >
      {enabled ? (
        <ShieldCheck className="h-3.5 w-3.5" />
      ) : (
        <ShieldOff className="h-3.5 w-3.5" />
      )}
      {enabled ? 'Keep-Away attivo' : 'Keep-Away disabilitato'}
    </button>
  )
}

export const SettingsGeneralTab: React.FC<Props> = ({ tenantId }) => {
  const [settings, setSettings] = useState<AppSetting[]>([])
  const [isFetching, setIsFetching] = useState(true)
  const [saveState, setSaveState] = useState<SaveState>('idle')
  const [lastSavedAt, setLastSavedAt] = useState<string | null>(null)
  const [keepAwayEnabled, setKeepAwayEnabled] = useState(false)

  useEffect(() => {
    // eslint-disable-next-line react/set-state-in-effect
    let cancelled = false
    setIsFetching(true)
    fetchAppSettings()
      .then((data) => {
        if (cancelled) return
        const list = Object.entries(data).map(([key, value]) => ({
          key,
          value,
          updatedAt: '',
        }))
        setSettings(list)
        const keepAway = list.find((s) => s.key === 'keep_away_enabled')
        setKeepAwayEnabled(keepAway?.value === 'true')
      })
      .catch(() => {
        if (cancelled) return
        setSettings([])
      })
      .finally(() => {
        if (!cancelled) setIsFetching(false)
      })
    return () => {
      cancelled = true
    }
  }, [tenantId])

  function handleChange(key: string, value: string): void {
    setSettings((prev) =>
      prev.map((s) => (s.key === key ? { ...s, value } : s)),
    )
  }

  async function handleSave(): Promise<void> {
    setSaveState('saving')
    // Sync keep-away state into settings before saving
    const payload = settings.reduce(
      (acc, s) => {
        acc[s.key] = s.value
        return acc
      },
      {} as Record<string, string>,
    )
    try {
      await updateAppSettings(payload)
      setSaveState('saved')
      setLastSavedAt(new Date().toLocaleTimeString())
      // Refresh keep-away flag
      const updated = await fetchAppSettings()
      setKeepAwayEnabled(updated['keep_away_enabled'] === 'true')
    } catch {
      setSaveState('error')
    }
  }

  async function handleKeepAwayToggle(enabled: boolean): Promise<void> {
    setSaveState('saving')
    try {
      await updateAppSettings({ keep_away_enabled: enabled ? 'true' : 'false' })
      setKeepAwayEnabled(enabled)
      setSaveState('saved')
      setLastSavedAt(new Date().toLocaleTimeString())
    } catch {
      setSaveState('error')
    }
  }

  if (isFetching && settings.length === 0) {
    return (
      <div className="flex h-32 items-center justify-center">
        <Loader2 className="h-5 w-5 animate-spin text-slate-400" />
      </div>
    )
  }

  return (
    <div className="space-y-6">
      {/* Keep-Away Section */}
      <section className="rounded-xl border border-slate-200 bg-white p-4 shadow-sm">
        <div className="mb-3 flex items-center gap-2">
          <ShieldCheck className="h-4 w-4 text-indigo-500" />
          <h2 className="text-base font-semibold text-slate-800">Keep-Away</h2>
        </div>
        <p className="mb-3 text-sm text-slate-500">
          Impedisce a Windows di andare in sospensione o bloccare lo schermo mentre MAFBot è in esecuzione.
          Richiede che il servizio Desktop sia attivo.
        </p>
        <KeepAwayToggle
          enabled={keepAwayEnabled}
          onChange={handleKeepAwayToggle}
        />
      </section>

      {/* General Settings Section */}
      <section className="rounded-xl border border-slate-200 bg-white p-4 shadow-sm">
        <div className="mb-4 flex items-center justify-between">
          <div className="flex items-center gap-2">
            <CheckCircle2 className="h-4 w-4 text-indigo-500" />
            <h2 className="text-base font-semibold text-slate-800">Impostazioni generali</h2>
          </div>
          {saveState === 'saved' && lastSavedAt && (
            <span className="text-xs text-emerald-600">Salvato alle {lastSavedAt}</span>
          )}
        </div>

        <div className="space-y-1">
          {settings.map((setting) => (
            <SettingRow
              key={setting.key}
              setting={setting}
              onChange={(value) => handleChange(setting.key, value)}
            />
          ))}
          {settings.length === 0 && (
            <p className="py-4 text-center text-sm text-slate-400">Nessuna impostatura disponibile</p>
          )}
        </div>

        <div className="mt-4 flex justify-end">
          <button
            type="button"
            onClick={handleSave}
            disabled={saveState === 'saving'}
            className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white transition hover:bg-indigo-700 disabled:cursor-not-allowed disabled:opacity-50"
          >
            {saveState === 'saving' ? (
              <>
                <Loader2 className="h-4 w-4 animate-spin" />
                Salvataggio...
              </>
            ) : saveState === 'saved' ? (
              <>
                <CheckCircle2 className="h-4 w-4" />
                Salva
              </>
            ) : (
              'Salva impostazioni'
            )}
          </button>
        </div>
      </section>

      {saveState === 'error' && (
        <div className="rounded-lg border border-red-200 bg-red-50 p-3 text-sm text-red-700">
          Errore nel salvataggio. Riprova.
        </div>
      )}
    </div>
  )
}

export default SettingsGeneralTab
