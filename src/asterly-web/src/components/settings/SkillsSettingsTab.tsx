import { useEffect, useState } from 'react'
import { fetchAgentSkills } from '../../api/client'
import type { AgentSkillsResponse } from '../../types/api'

/** Read-only list of the Agent Skills (SKILL.md folders) the bots can load, with where each one comes from. */
export function SkillsSettingsTab() {
  const [data, setData] = useState<AgentSkillsResponse | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)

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
  }, [attempt])

  const loading = data === null && error === null
  const skillCount = data?.skills.length ?? 0

  return (
    <section
      aria-labelledby="settings-skills-heading"
      aria-busy={loading}
      className="space-y-4 rounded-xl border border-slate-200 bg-white p-6 shadow-sm"
    >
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

      {!error && (
        <p role="status" className="text-sm text-slate-600">
          {loading
            ? 'Loading skills…'
            : `${skillCount} ${skillCount === 1 ? 'skill' : 'skills'} loaded.`}
        </p>
      )}

      {loading && (
        <div aria-hidden="true" className="space-y-2">
          <div className="h-14 animate-pulse rounded-lg bg-slate-100" />
          <div className="h-14 animate-pulse rounded-lg bg-slate-100" />
        </div>
      )}

      {error && (
        <div className="space-y-2">
          <p role="alert" className="rounded-lg border border-rose-200 bg-rose-50 px-3 py-2 text-sm text-rose-700">
            {error}
          </p>
          <button
            type="button"
            onClick={() => {
              setError(null)
              setAttempt((current) => current + 1)
            }}
            className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50 focus-visible:outline focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-indigo-600"
          >
            Try again
          </button>
        </div>
      )}

      {data && data.skills.length === 0 && data.invalid.length === 0 && (
        <p className="text-sm text-slate-600">
          No skills found yet. Put a folder with a SKILL.md in{' '}
          <span className="break-all font-mono">{data.globalFolder}</span> to add one.
        </p>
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
                {issue.path ? (
                  <>
                    <span className="break-all">{issue.path}</span>: {issue.reason}
                  </>
                ) : (
                  <>
                    {issue.room ? <span className="font-medium">{issue.room}</span> : null}
                    {issue.room ? ': ' : null}
                    {issue.reason}
                  </>
                )}
              </li>
            ))}
          </ul>
        </div>
      )}
    </section>
  )
}
