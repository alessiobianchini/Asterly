import { useState, type FormEvent } from 'react'
import { Pencil, Plus, Trash2 } from 'lucide-react'
import { createPlugin, deletePlugin, updatePlugin } from '../../api/client'
import type { PluginResponse, PluginUpsertRequest } from '../../types/api'

interface PluginFormState {
  name: string
  kind: string
  endpointOrCommand: string
  isEnabled: boolean
  configJson: string
}

function emptyPluginForm(): PluginFormState {
  return {
    name: '',
    kind: 'MCP',
    endpointOrCommand: '',
    isEnabled: true,
    configJson: '{}',
  }
}

function pluginToForm(plugin: PluginResponse): PluginFormState {
  return {
    name: plugin.name,
    kind: plugin.kind,
    endpointOrCommand: plugin.endpointOrCommand,
    isEnabled: plugin.isEnabled,
    configJson: plugin.configJson || '{}',
  }
}

export interface PluginsSettingsTabProps {
  plugins: PluginResponse[]
  onPluginsChange: (plugins: PluginResponse[]) => void
}

export function PluginsSettingsTab({ plugins, onPluginsChange }: PluginsSettingsTabProps) {
  const [editingId, setEditingId] = useState<string | null>(null)
  const [isFormOpen, setIsFormOpen] = useState(false)
  const [form, setForm] = useState<PluginFormState>(() => emptyPluginForm())
  const [isSaving, setIsSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const editingPlugin = editingId ? plugins.find((p) => p.id === editingId) ?? null : null

  function openCreateForm() {
    setEditingId(null)
    setForm(emptyPluginForm())
    setError(null)
    setIsFormOpen(true)
  }

  function openEditForm(plugin: PluginResponse) {
    setEditingId(plugin.id)
    setForm(pluginToForm(plugin))
    setError(null)
    setIsFormOpen(true)
  }

  function closeForm() {
    setIsFormOpen(false)
    setEditingId(null)
    setError(null)
  }

  async function handleSubmit(e: FormEvent) {
    e.preventDefault()
    setError(null)
    setIsSaving(true)

    const payload: PluginUpsertRequest = {
      name: form.name.trim(),
      kind: form.kind.trim() || 'MCP',
      endpointOrCommand: form.endpointOrCommand.trim(),
      isEnabled: form.isEnabled,
      configJson: form.configJson.trim() || '{}',
    }

    try {
      if (editingId) {
        const updated = await updatePlugin(editingId, payload)
        onPluginsChange(plugins.map((p) => (p.id === editingId ? updated : p)))
      } else {
        const created = await createPlugin(payload)
        onPluginsChange([...plugins, created])
      }
      closeForm()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save plugin.')
    } finally {
      setIsSaving(false)
    }
  }

  async function handleToggleEnabled(plugin: PluginResponse) {
    setError(null)
    try {
      const updated = await updatePlugin(plugin.id, {
        name: plugin.name,
        kind: plugin.kind,
        endpointOrCommand: plugin.endpointOrCommand,
        isEnabled: !plugin.isEnabled,
        configJson: plugin.configJson,
      })
      onPluginsChange(plugins.map((p) => (p.id === plugin.id ? updated : p)))
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to toggle plugin.')
    }
  }

  async function handleDelete(plugin: PluginResponse) {
    setError(null)
    try {
      await deletePlugin(plugin.id)
      onPluginsChange(plugins.filter((p) => p.id !== plugin.id))
      if (editingId === plugin.id) {
        closeForm()
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to delete plugin.')
    }
  }

  return (
    <div className="space-y-6">
      <div className="flex items-center justify-between">
        <div>
          <h2 className="text-lg font-semibold text-slate-900">Plugins &amp; MCP</h2>
          <p className="text-sm text-slate-500">
            Register external MCP servers and tool plugins that can be bound to bots.
          </p>
        </div>
        <button
          type="button"
          onClick={openCreateForm}
          className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-sm font-medium text-white shadow-xs hover:bg-indigo-700"
        >
          <Plus className="h-4 w-4" />
          Add Plugin
        </button>
      </div>

      {error && (
        <div
          role="alert"
          className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
        >
          {error}
        </div>
      )}

      {isFormOpen && (
        <form
          onSubmit={handleSubmit}
          className="space-y-4 rounded-xl border border-slate-200 bg-white p-5 shadow-xs"
        >
          <div className="flex items-center justify-between border-b border-slate-100 pb-3">
            <h3 className="text-base font-semibold text-slate-900">
              {editingId ? `Edit ${editingPlugin?.name ?? 'Plugin'}` : 'Register Plugin / MCP'}
            </h3>
            <button
              type="button"
              onClick={closeForm}
              className="text-sm text-slate-500 hover:text-slate-700"
            >
              Cancel
            </button>
          </div>

          <div className="grid gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="plugin-name" className="block text-sm font-medium text-slate-700">
                Plugin Name
              </label>
              <input
                id="plugin-name"
                type="text"
                required
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                placeholder="e.g. github-mcp"
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
            </div>

            <div>
              <label htmlFor="plugin-kind" className="block text-sm font-medium text-slate-700">
                Kind
              </label>
              <select
                id="plugin-kind"
                value={form.kind}
                onChange={(e) => setForm((f) => ({ ...f, kind: e.target.value }))}
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              >
                <option value="MCP">MCP</option>
                <option value="Plugin">Plugin</option>
              </select>
            </div>
          </div>

          <div>
            <label htmlFor="plugin-endpoint" className="block text-sm font-medium text-slate-700">
              Endpoint or Command
            </label>
            <input
              id="plugin-endpoint"
              type="text"
              value={form.endpointOrCommand}
              onChange={(e) => setForm((f) => ({ ...f, endpointOrCommand: e.target.value }))}
              placeholder="https://mcp.example.com or npx @modelcontextprotocol/server-..."
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
          </div>

          <div>
            <label htmlFor="plugin-config" className="block text-sm font-medium text-slate-700">
              Config JSON
            </label>
            <textarea
              id="plugin-config"
              rows={3}
              value={form.configJson}
              onChange={(e) => setForm((f) => ({ ...f, configJson: e.target.value }))}
              className="mt-1 w-full rounded-lg border border-slate-300 font-mono text-xs text-slate-900 px-3 py-2 focus:border-indigo-500 focus:outline-none"
            />
          </div>

          <div className="flex items-center justify-between pt-2">
            <label className="inline-flex items-center gap-2 text-sm text-slate-700">
              <input
                type="checkbox"
                checked={form.isEnabled}
                onChange={(e) => setForm((f) => ({ ...f, isEnabled: e.target.checked }))}
              />
              Enabled
            </label>
            <button
              type="submit"
              disabled={isSaving}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60"
            >
              {isSaving ? 'Saving...' : editingId ? 'Save Plugin' : 'Create Plugin'}
            </button>
          </div>
        </form>
      )}

      <div className="space-y-3">
        {plugins.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
            No plugins or MCP servers registered yet.
          </div>
        ) : (
          plugins.map((plugin) => (
            <div
              key={plugin.id}
              className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-4 shadow-xs"
            >
              <div className="min-w-0">
                <div className="flex items-center gap-2">
                  <span className="font-semibold text-slate-900">{plugin.name}</span>
                  <span className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600">
                    {plugin.kind}
                  </span>
                  {!plugin.isEnabled && (
                    <span className="rounded-full bg-slate-200 px-2 py-0.5 text-xs font-medium text-slate-600">
                      Disabled
                    </span>
                  )}
                </div>
                {plugin.endpointOrCommand && (
                  <p className="mt-1 truncate font-mono text-xs text-slate-500">
                    {plugin.endpointOrCommand}
                  </p>
                )}
              </div>

              <div className="flex items-center gap-2">
                <label className="inline-flex cursor-pointer items-center gap-1.5 text-xs font-medium text-slate-600">
                  <input
                    type="checkbox"
                    aria-label={`Toggle ${plugin.name}`}
                    checked={plugin.isEnabled}
                    onChange={() => void handleToggleEnabled(plugin)}
                  />
                  Enabled
                </label>
                <button
                  type="button"
                  aria-label={`Edit ${plugin.name}`}
                  onClick={() => openEditForm(plugin)}
                  className="rounded-lg border border-slate-200 p-2 text-slate-600 hover:bg-slate-50 hover:text-slate-900"
                >
                  <Pencil className="h-4 w-4" />
                </button>
                <button
                  type="button"
                  aria-label={`Delete ${plugin.name}`}
                  onClick={() => void handleDelete(plugin)}
                  className="rounded-lg border border-slate-200 p-2 text-slate-500 hover:border-red-200 hover:bg-red-50 hover:text-red-600"
                >
                  <Trash2 className="h-4 w-4" />
                </button>
              </div>
            </div>
          ))
        )}
      </div>
    </div>
  )
}
