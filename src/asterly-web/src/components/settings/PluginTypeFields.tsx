import type { Dispatch, SetStateAction } from 'react'
import { parseConfigMap, updateConfigKey } from './pluginConfigJson'

export interface PluginFormState {
  name: string
  kind: string
  endpointOrCommand: string
  isEnabled: boolean
  configJson: string
}

/** The fields that only one built-in plugin type has. A type without any, such as MCP, renders nothing. */
export function PluginTypeFields({
  form,
  setForm,
}: {
  form: PluginFormState
  setForm: Dispatch<SetStateAction<PluginFormState>>
}) {
  return (
    <>
      {form.kind === 'builtin:cli-agent' && (
        <div className="grid gap-3 rounded-lg border border-slate-200 bg-slate-50 p-3 sm:grid-cols-3">
          <div>
            <label htmlFor="cli-cmd" className="block text-xs font-medium text-slate-700">
              CLI Tool
            </label>
            <select
              id="cli-cmd"
              value={form.endpointOrCommand || 'claude'}
              onChange={(e) => setForm((f) => ({ ...f, endpointOrCommand: e.target.value }))}
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            >
              <option value="claude">claude (Claude Code)</option>
              <option value="agy">agy (Antigravity)</option>
              <option value="codex">codex (Codex CLI)</option>
              <option value="gh">gh (GitHub CLI)</option>
            </select>
          </div>
          <div>
            <label htmlFor="cli-workspaces" className="block text-xs font-medium text-slate-700">
              Allowed Workspaces (;-separated)
            </label>
            <input
              id="cli-workspaces"
              type="text"
              value={parseConfigMap(form.configJson).allowedWorkspaces ?? ''}
              onChange={(e) =>
                setForm((f) => ({
                  ...f,
                  configJson: updateConfigKey(f.configJson, 'allowedWorkspaces', e.target.value),
                }))
              }
              placeholder="D:\Git\MyProject"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="cli-timeout" className="block text-xs font-medium text-slate-700">
              Timeout (seconds)
            </label>
            <input
              id="cli-timeout"
              type="number"
              min={5}
              max={600}
              value={parseConfigMap(form.configJson).timeoutSeconds ?? '120'}
              onChange={(e) =>
                setForm((f) => ({
                  ...f,
                  configJson: updateConfigKey(f.configJson, 'timeoutSeconds', e.target.value),
                }))
              }
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
        </div>
      )}

      {form.kind === 'builtin:terminal' && (
        <div className="grid gap-3 rounded-lg border border-slate-200 bg-slate-50 p-3 sm:grid-cols-3">
          <div>
            <label htmlFor="term-shell" className="block text-xs font-medium text-slate-700">
              Shell
            </label>
            <select
              id="term-shell"
              value={form.endpointOrCommand || 'powershell'}
              onChange={(e) => setForm((f) => ({ ...f, endpointOrCommand: e.target.value }))}
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            >
              <option value="powershell">powershell (Windows PowerShell)</option>
              <option value="pwsh">pwsh (PowerShell 7+)</option>
              <option value="cmd">cmd (Command Prompt)</option>
              <option value="bash">bash</option>
              <option value="sh">sh</option>
            </select>
          </div>
          <div>
            <label htmlFor="term-workspaces" className="block text-xs font-medium text-slate-700">
              Allowed Workspaces (;-separated)
            </label>
            <input
              id="term-workspaces"
              type="text"
              value={parseConfigMap(form.configJson).allowedWorkspaces ?? ''}
              onChange={(e) =>
                setForm((f) => ({
                  ...f,
                  configJson: updateConfigKey(f.configJson, 'allowedWorkspaces', e.target.value),
                }))
              }
              placeholder="D:\Git\MyProject"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="term-timeout" className="block text-xs font-medium text-slate-700">
              Timeout (seconds)
            </label>
            <input
              id="term-timeout"
              type="number"
              min={5}
              max={300}
              value={parseConfigMap(form.configJson).timeoutSeconds ?? '60'}
              onChange={(e) =>
                setForm((f) => ({
                  ...f,
                  configJson: updateConfigKey(f.configJson, 'timeoutSeconds', e.target.value),
                }))
              }
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
        </div>
      )}

      {form.kind === 'builtin:web-search' && (
        <div className="grid gap-3 rounded-lg border border-slate-200 bg-slate-50 p-3 sm:grid-cols-2">
          <div>
            <label htmlFor="ws-provider" className="block text-xs font-medium text-slate-700">
              Search Provider
            </label>
            <select
              id="ws-provider"
              value={parseConfigMap(form.configJson).provider ?? 'duckduckgo'}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'provider', e.target.value) }))
              }
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            >
              <option value="duckduckgo">DuckDuckGo (no key)</option>
              <option value="tavily">Tavily</option>
              <option value="searxng">SearXNG</option>
            </select>
          </div>
          <div>
            <label htmlFor="ws-apikey" className="block text-xs font-medium text-slate-700">
              API Key (if Tavily; *** to keep)
            </label>
            <input
              id="ws-apikey"
              type="password"
              value={parseConfigMap(form.configJson).apiKey ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'apiKey', e.target.value) }))
              }
              placeholder="Optional API key"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
        </div>
      )}

      {form.kind === 'builtin:jira' && (
        <div className="grid gap-3 rounded-lg border border-slate-200 bg-slate-50 p-3 sm:grid-cols-3">
          <div>
            <label htmlFor="jira-project" className="block text-xs font-medium text-slate-700">
              Project Key
            </label>
            <input
              id="jira-project"
              type="text"
              value={parseConfigMap(form.configJson).projectKey ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'projectKey', e.target.value) }))
              }
              placeholder="PROJ"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="jira-email" className="block text-xs font-medium text-slate-700">
              User Email
            </label>
            <input
              id="jira-email"
              type="email"
              value={parseConfigMap(form.configJson).email ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'email', e.target.value) }))
              }
              placeholder="you@company.com"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="jira-token" className="block text-xs font-medium text-slate-700">
              API Token (*** to keep)
            </label>
            <input
              id="jira-token"
              type="password"
              value={parseConfigMap(form.configJson).token ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'token', e.target.value) }))
              }
              placeholder="Jira API token"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
        </div>
      )}

      {form.kind === 'builtin:sql-readonly' && (
        <div className="rounded-lg border border-slate-200 bg-slate-50 p-3">
          <label htmlFor="sql-maxrows" className="block text-xs font-medium text-slate-700">
            Max Rows Returned (1-500)
          </label>
          <input
            id="sql-maxrows"
            type="number"
            min={1}
            max={500}
            value={parseConfigMap(form.configJson).maxRows ?? '50'}
            onChange={(e) =>
              setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'maxRows', e.target.value) }))
            }
            className="mt-1 w-40 rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
          />
        </div>
      )}

      {form.kind === 'builtin:github' && (
        <div className="grid gap-3 rounded-lg border border-slate-200 bg-slate-50 p-3 sm:grid-cols-3">
          <div>
            <label htmlFor="gh-owner" className="block text-xs font-medium text-slate-700">
              GitHub Owner
            </label>
            <input
              id="gh-owner"
              type="text"
              value={parseConfigMap(form.configJson).owner ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'owner', e.target.value) }))
              }
              placeholder="octocat"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="gh-repo" className="block text-xs font-medium text-slate-700">
              Repository
            </label>
            <input
              id="gh-repo"
              type="text"
              value={parseConfigMap(form.configJson).repo ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'repo', e.target.value) }))
              }
              placeholder="hello-world"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="gh-token" className="block text-xs font-medium text-slate-700">
              Token (leave *** to keep)
            </label>
            <input
              id="gh-token"
              type="password"
              value={parseConfigMap(form.configJson).token ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'token', e.target.value) }))
              }
              placeholder="ghp_..."
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
        </div>
      )}

      {form.kind === 'builtin:azure-devops' && (
        <div className="grid gap-3 rounded-lg border border-slate-200 bg-slate-50 p-3 sm:grid-cols-3">
          <div>
            <label htmlFor="ado-org" className="block text-xs font-medium text-slate-700">
              Organization
            </label>
            <input
              id="ado-org"
              type="text"
              value={parseConfigMap(form.configJson).organization ?? ''}
              onChange={(e) =>
                setForm((f) => ({
                  ...f,
                  configJson: updateConfigKey(f.configJson, 'organization', e.target.value),
                }))
              }
              placeholder="my-org"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="ado-project" className="block text-xs font-medium text-slate-700">
              Project
            </label>
            <input
              id="ado-project"
              type="text"
              value={parseConfigMap(form.configJson).project ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'project', e.target.value) }))
              }
              placeholder="MyProject"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
          <div>
            <label htmlFor="ado-pat" className="block text-xs font-medium text-slate-700">
              PAT (leave *** to keep)
            </label>
            <input
              id="ado-pat"
              type="password"
              value={parseConfigMap(form.configJson).pat ?? ''}
              onChange={(e) =>
                setForm((f) => ({ ...f, configJson: updateConfigKey(f.configJson, 'pat', e.target.value) }))
              }
              placeholder="Azure DevOps PAT"
              className="mt-1 w-full rounded-md border border-slate-300 bg-white px-2.5 py-1.5 text-sm"
            />
          </div>
        </div>
      )}
    </>
  )
}
