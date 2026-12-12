import { useEffect, useState } from 'react'
import { fetchAgentSkills } from '../../api/client'
import type { AgentSkillsResponse } from '../../types/api'

/** Read-only list of the Agent Skills (SKILL.md folders) the bots can load, with where each one comes from. */
export function SkillsSettingsTab() {
  const [data, setData] = useState<AgentSkillsResponse | null>(null)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    fetchAgentSkills()
      .then((response) => {
        if (!cancelled) setData(response)
      })
      .catch((err: unknown) => {
        if (!cancelled) setError(err instanceof Error ? err.message : 'Failed to load the skills.')
      })
    return () => {
      cancelled = true
    }
  }, [])

  return (
    <section aria-labelledby="settings-skills-heading" className="space-y-4 rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
      <div>
        <h2 id="settings-skills-heading" className="text-lg font-semibold text-slate-900">Skills</h2>
        <p className="text-sm text-slate-500">
          Agent Skills are folders with a <code>SKILL.md</code>. Bots see each name and description and read the rest
          with the read-only <code>skill_load</code> tool. Skills never run code or change approvals.
        </p>
        {data && (
          <p className="mt-1 text-sm text-slate-500">
            Global folder: <code className="break-all">{data.globalFolder}</code>. A room can add skills in
            <code> .claude/skills</code>, <code>.agents/skills</code> or <code>skills</code> inside its allowed folders.
          </p>
        )}
      </div>
      {error && (
        <p role="alert" className="rounded-lg border border-rose-200 bg-rose-50 px-3 py-2 text-sm text-rose-700">
          {error}
        </p>
      )}
      {data && data.skills.length === 0 && data.invalid.length === 0 && (
        <p className="text-sm text-slate-600">No skills found yet. Put a folder with a SKILL.md in the global folder to add one.</p>
      )}
      {data && data.skills.length > 0 && (
        <ul className="divide-y divide-slate-200 rounded-lg border border-slate-200">
          {data.skills.map((skill) => (
            <li key={`${skill.source}:${skill.room ?? ''}:${skill.path}`} data-skill={skill.name} className="space-y-1 px-4 py-3">
              <div className="flex flex-wrap items-center gap-2">
                <span className="font-medium text-slate-900">{skill.name}</span>
                <span className="rounded-full bg-slate-100 px-2 py-0.5 text-caption font-medium text-slate-700">
                  {skill.source === 'global' ? 'Global' : `Room: ${skill.room ?? ''}`}
                </span>
                {!skill.active && (
                  <span className="rounded-full bg-amber-100 px-2 py-0.5 text-caption font-medium text-amber-800">
                    {skill.source === 'global' && skill.overriddenInRooms.length > 0
                      ? `Overridden in ${skill.overriddenInRooms.join(', ')}`
                      : 'Overridden'}
                  </span>
                )}
              </div>
              <p className="text-sm text-slate-600">{skill.description}</p>
              <p className="break-all text-xs text-slate-500">{skill.path}</p>
            </li>
          ))}
        </ul>
      )}
      {data && data.invalid.length > 0 && (
        <div>
          <h3 className="text-sm font-semibold text-slate-900">Not loaded</h3>
          <ul className="mt-1 space-y-1">
            {data.invalid.map((issue) => (
              <li key={`${issue.room ?? 'global'}:${issue.path}`} className="text-sm text-rose-700">
                <span className="break-all">{issue.path}</span>: {issue.reason}
              </li>
            ))}
          </ul>
        </div>
      )}
    </section>
  )
}
