import { useState } from 'react'
import { fetchAgentSkills, fetchBotSkills } from '../../api/client'
import type { AgentSkillsResponse, BotSkillCatalog, BotSkillPreferences } from '../../types/api'
import { LimitedTextarea } from './LimitedTextarea'
import { SKILL_INSTRUCTIONS_MAX_LENGTH } from './textLimits'

const agentSkillsKey = 'agentSkills'
const maxAgentSkillAssignments = 128

function uniqueAgentSkills(skills: AgentSkillsResponse['skills']) {
  const byName = new Map<string, AgentSkillsResponse['skills'][number]>()
  for (const skill of skills) {
    const current = byName.get(skill.name)
    if (!current || (!current.active && skill.active)) byName.set(skill.name, skill)
  }
  return [...byName.values()].sort((left, right) => left.name.localeCompare(right.name))
}

interface BotSkillsEditorProps {
  botName: string
  value: BotSkillPreferences
  onChange: (value: BotSkillPreferences) => void
}

export function BotSkillsEditor({ botName, value, onChange }: BotSkillsEditorProps) {
  const [catalog, setCatalog] = useState<BotSkillCatalog | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [agentSkills, setAgentSkills] = useState<AgentSkillsResponse | null>(null)
  const [agentSkillsLoading, setAgentSkillsLoading] = useState(false)
  const [agentSkillsError, setAgentSkillsError] = useState<string | null>(null)
  const overrides: Record<string, unknown> = JSON.parse(value.skillOverridesJson)
  const assignedAgentSkillNames = Array.isArray(overrides[agentSkillsKey])
    ? overrides[agentSkillsKey].filter((name): name is string => typeof name === 'string')
    : []
  const availableAgentSkills = agentSkills ? uniqueAgentSkills(agentSkills.skills) : []
  const availableAgentSkillNames = new Set(availableAgentSkills.map((skill) => skill.name))
  const unavailableAgentSkillNames = assignedAgentSkillNames.filter((name) => !availableAgentSkillNames.has(name))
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

  async function loadAgentSkills() {
    setAgentSkillsLoading(true)
    setAgentSkillsError(null)
    try {
      setAgentSkills(await fetchAgentSkills())
    } catch (err) {
      setAgentSkillsError(err instanceof Error ? err.message : 'Failed to load Agent Skills.')
    } finally {
      setAgentSkillsLoading(false)
    }
  }

  function setOverride(id: string, text: string | null | undefined) {
    const next = { ...overrides }
    if (text === undefined) delete next[id]
    else next[id] = text
    onChange({ ...value, skillOverridesJson: JSON.stringify(next) })
  }

  function setAgentSkill(name: string, enabled: boolean) {
    const selected = new Set(assignedAgentSkillNames)
    if (enabled) selected.add(name)
    else selected.delete(name)
    const next = { ...overrides }
    if (selected.size === 0) delete next[agentSkillsKey]
    else next[agentSkillsKey] = [...selected].sort()
    onChange({ ...value, skillOverridesJson: JSON.stringify(next) })
  }

  return (
    <div className="space-y-3">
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
              const skillOverride = overrides[skill.id]
              const enabled = skillOverride !== null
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
                  <div>
                    <label htmlFor={`skill-instructions-${skill.id}`} className="block text-xs text-slate-600">
                      Instructions: {skill.name}
                    </label>
                    <LimitedTextarea id={`skill-instructions-${skill.id}`} rows={4} required={enabled}
                      limit={SKILL_INSTRUCTIONS_MAX_LENGTH} disabled={!enabled}
                      className="mt-1 block w-full rounded-lg border border-slate-300 p-2 text-sm text-slate-900"
                      value={typeof skillOverride === 'string' ? skillOverride : skill.instructions}
                      onChange={(e) => setOverride(skill.id, e.target.value)} />
                  </div>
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
    <section className="space-y-3 rounded-lg border border-slate-200 p-4" aria-label="Agent Skills" aria-busy={agentSkillsLoading}>
      <div>
        <h4 className="text-sm font-semibold text-slate-800">Agent Skills for this bot</h4>
        <p className="text-xs text-slate-500">
          Only selected skills are listed to this bot. A room uses its matching skill version and existing room-over-global precedence.
          Skills remain guidance and do not grant tools or permissions.
        </p>
      </div>
      {!agentSkills && !agentSkillsError && (
        <button type="button" disabled={agentSkillsLoading} onClick={loadAgentSkills}
          className="text-sm font-medium text-indigo-600 disabled:opacity-50">
          {agentSkillsLoading ? 'Loading Agent Skills...' : 'Load Agent Skills'}
        </button>
      )}
      {agentSkillsError && (
        <div className="space-y-2">
          <p role="alert" className="text-sm text-red-700">{agentSkillsError}</p>
          <button type="button" disabled={agentSkillsLoading} onClick={loadAgentSkills}
            className="text-sm font-medium text-indigo-600 disabled:opacity-50">
            Try again
          </button>
        </div>
      )}
      {agentSkills && agentSkills.skills.length === 0 && (
        <p role="status" className="text-sm text-slate-600">
          No valid Agent Skills are currently loaded. Check Settings &gt; Skills for invalid files.
        </p>
      )}
      {agentSkills && availableAgentSkills.length > 0 && (
        <fieldset className="space-y-3">
          <legend className="text-xs font-medium text-slate-600">
            Available Agent Skills ({assignedAgentSkillNames.length} of {maxAgentSkillAssignments} assigned)
          </legend>
          {availableAgentSkills.map((skill) => (
            <div key={skill.name} className="space-y-1 border-t border-slate-100 pt-3">
              <label className="flex items-center gap-2 text-sm font-medium text-slate-800">
                <input type="checkbox" checked={assignedAgentSkillNames.includes(skill.name)}
                  disabled={!assignedAgentSkillNames.includes(skill.name) &&
                    assignedAgentSkillNames.length >= maxAgentSkillAssignments}
                  aria-label={`Assign ${skill.name} to ${botName}`}
                  onChange={(event) => setAgentSkill(skill.name, event.target.checked)} />
                {skill.name}
              </label>
              <p className="text-xs text-slate-500">{skill.description}</p>
              <p className="text-xs text-slate-500">
                {skill.source === 'global' ? 'Global skill' : `Room skill: ${skill.room ?? 'unknown room'}`}
              </p>
            </div>
          ))}
        </fieldset>
      )}
      {agentSkills && unavailableAgentSkillNames.length > 0 && (
        <fieldset className="space-y-2">
          <legend className="text-xs font-medium text-slate-600">Assignments not currently loaded</legend>
          {unavailableAgentSkillNames.map((name) => (
            <label key={name} className="flex items-center gap-2 text-sm text-slate-700">
              <input type="checkbox" checked
                aria-label={`Keep unavailable Agent Skill ${name} assigned to ${botName}`}
                onChange={() => setAgentSkill(name, false)} />
              Keep {name} assigned
            </label>
          ))}
        </fieldset>
      )}
    </section>
    </div>
  )
}
