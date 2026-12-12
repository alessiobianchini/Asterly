import { useState } from 'react'
import { fetchBotSkills } from '../../api/client'
import type { BotSkillCatalog, BotSkillPreferences } from '../../types/api'

interface BotSkillsEditorProps {
  botName: string
  value: BotSkillPreferences
  onChange: (value: BotSkillPreferences) => void
}

export function BotSkillsEditor({ botName, value, onChange }: BotSkillsEditorProps) {
  const [catalog, setCatalog] = useState<BotSkillCatalog | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const overrides: Record<string, string | null> = JSON.parse(value.skillOverridesJson)
  const profile = catalog?.profiles.find((p) => value.skillProfile === 'auto'
    ? p.botNames.some((name) => name.toLowerCase() === botName.toLowerCase())
    : p.id === value.skillProfile)
  const selectedIds = new Set(['verification-before-completion', ...(profile?.skillIds ?? [])])

  async function loadCatalog() {
    setLoading(true)
    setError(null)
    try {
      setCatalog(await fetchBotSkills())
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load default skills.')
    } finally {
      setLoading(false)
    }
  }

  function setOverride(id: string, text: string | null | undefined) {
    const next = { ...overrides }
    if (text === undefined) delete next[id]
    else next[id] = text
    onChange({ ...value, skillOverridesJson: JSON.stringify(next) })
  }

  return (
    <section className="space-y-3 rounded-lg border border-slate-200 p-4" aria-label="Default skills">
      <h4 className="text-sm font-semibold text-slate-800">Default skills</h4>
      <p className="text-xs text-slate-500">
        Curated, bundled prompt guidance adapted from obra/superpowers (MIT).
        Skills never enable plugins, grant permissions, or replace your system prompt.
      </p>
      <label className="flex items-center gap-2 text-sm text-slate-700">
        <input type="checkbox" checked={value.defaultSkillsEnabled}
          onChange={(e) => onChange({ ...value, defaultSkillsEnabled: e.target.checked })} />
        Enable default skills
      </label>
      {!catalog && (
        <button type="button" disabled={loading} onClick={loadCatalog}
          className="text-sm font-medium text-indigo-600 disabled:opacity-50">
          {loading ? 'Loading skills...' : 'Browse and customize skills'}
        </button>
      )}
      {error && <p role="alert" className="text-sm text-red-700">{error} Retry using the button above.</p>}
      {catalog && (
        <>
          <label className="block text-sm text-slate-700">
            Skill role profile
            <select className="mt-1 block w-full rounded-lg border border-slate-300 bg-white p-2 text-sm"
              value={value.skillProfile} onChange={(e) => onChange({ ...value, skillProfile: e.target.value })}>
              <option value="auto">Auto (starter bot name; otherwise general)</option>
              {catalog.profiles.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
            </select>
          </label>
          <p className="text-xs text-slate-500">
            Selected: {profile?.name ?? 'General / research'}. Auto recognizes only the ten starter bot names,
            not free-text descriptions. Choose an explicit role for custom or renamed bots.
            Disabled defaults and edits are retained when switching profiles.
          </p>
          <fieldset disabled={!value.defaultSkillsEnabled} className="space-y-3 disabled:opacity-60">
            <legend className="text-xs font-medium text-slate-600">Skills for this profile</legend>
            {catalog.skills.filter((s) => selectedIds.has(s.id)).map((skill) => {
              const enabled = overrides[skill.id] !== null
              return (
                <div key={skill.id} className="space-y-2 border-t border-slate-100 pt-3">
                  <label className="flex items-center gap-2 text-sm font-medium text-slate-800">
                    <input type="checkbox" checked={enabled}
                      onChange={(e) => setOverride(skill.id, e.target.checked ? undefined : null)} />
                    Enable {skill.name}
                  </label>
                  <p className="text-xs text-slate-500">{skill.purpose}</p>
                  <p className="flex gap-3 text-xs text-indigo-600">
                    <a href={skill.sourceUrl} target="_blank" rel="noreferrer">Source: {skill.name}</a>
                    <a href={skill.licenseUrl} target="_blank" rel="noreferrer">{skill.license} license</a>
                  </p>
                  <label className="block text-xs text-slate-600">
                    Instructions: {skill.name}
                    <textarea rows={4} required={enabled} maxLength={4000} disabled={!enabled}
                      className="mt-1 block w-full rounded-lg border border-slate-300 p-2 text-sm text-slate-900"
                      value={overrides[skill.id] ?? skill.instructions}
                      onChange={(e) => setOverride(skill.id, e.target.value)} />
                  </label>
                  <button type="button" className="text-xs text-indigo-600"
                    onClick={() => setOverride(skill.id, undefined)}>
                    Restore bundled {skill.name}
                  </button>
                  {!enabled && <p className="text-xs text-slate-500">Re-enabling restores the bundled text.</p>}
                </div>
              )
            })}
          </fieldset>
          <details className="text-xs text-slate-500">
            <summary>Source attribution and license notice</summary>
            <pre className="mt-2 whitespace-pre-wrap">{catalog.licenseNotice}</pre>
          </details>
        </>
      )}
    </section>
  )
}
