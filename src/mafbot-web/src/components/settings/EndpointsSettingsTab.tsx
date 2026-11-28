import { useState, type FormEvent } from 'react'
import { KeyRound, Pencil, Plus, RefreshCw, Star, Trash2 } from 'lucide-react'
import {
  createEndpoint,
  deleteEndpoint,
  discoverEndpointModels,
  updateEndpoint,
} from '../../api/client'
import type { LlmEndpointResponse, LlmEndpointUpsertRequest } from '../../types/api'

interface EndpointFormState {
  name: string
  baseUrl: string
  apiKey: string
  modelId: string
  isDefault: boolean
}

function emptyEndpointForm(): EndpointFormState {
  return {
    name: '',
    baseUrl: '',
    apiKey: '',
    modelId: '',
    isDefault: false,
  }
}

function endpointToForm(endpoint: LlmEndpointResponse): EndpointFormState {
  return {
    name: endpoint.name,
    baseUrl: endpoint.baseUrl,
    apiKey: '',
    modelId: endpoint.modelId,
    isDefault: endpoint.isDefault,
  }
}

export interface EndpointsSettingsTabProps {
  endpoints: LlmEndpointResponse[]
  onEndpointsChange: (endpoints: LlmEndpointResponse[]) => void
}

export function EndpointsSettingsTab({
  endpoints,
  onEndpointsChange,
}: EndpointsSettingsTabProps) {
  const [editingId, setEditingId] = useState<string | null>(null)
  const [isFormOpen, setIsFormOpen] = useState(false)
  const [form, setForm] = useState<EndpointFormState>(() => emptyEndpointForm())
  const [isSaving, setIsSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [discoveringId, setDiscoveringId] = useState<string | null>(null)
  const [discoveredByEndpoint, setDiscoveredByEndpoint] = useState<Record<string, string[]>>({})

  const editingEndpoint = editingId ? endpoints.find((e) => e.id === editingId) ?? null : null

  function openCreateForm() {
    setEditingId(null)
    setForm(emptyEndpointForm())
    setError(null)
    setIsFormOpen(true)
  }

  function openEditForm(endpoint: LlmEndpointResponse) {
    setEditingId(endpoint.id)
    setForm(endpointToForm(endpoint))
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

    const trimmedKey = form.apiKey.trim()
    const payload: LlmEndpointUpsertRequest = {
      name: form.name.trim(),
      baseUrl: form.baseUrl.trim(),
      apiKey: editingId ? (trimmedKey ? trimmedKey : null) : trimmedKey,
      modelId: form.modelId.trim() || null,
      isDefault: form.isDefault,
    }

    try {
      if (editingId) {
        const updated = await updateEndpoint(editingId, payload)
        onEndpointsChange(
          endpoints.map((ep) => {
            if (ep.id === editingId) return updated
            return updated.isDefault ? { ...ep, isDefault: false } : ep
          }),
        )
      } else {
        const created = await createEndpoint(payload)
        const next = created.isDefault
          ? endpoints.map((ep) => ({ ...ep, isDefault: false }))
          : endpoints
        onEndpointsChange([...next, created])
      }
      closeForm()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save endpoint.')
    } finally {
      setIsSaving(false)
    }
  }

  async function handleDelete(endpoint: LlmEndpointResponse) {
    if (!window.confirm(`Delete LLM endpoint "${endpoint.name}"?`)) {
      return
    }
    setError(null)
    try {
      await deleteEndpoint(endpoint.id)
      onEndpointsChange(endpoints.filter((ep) => ep.id !== endpoint.id))
      if (editingId === endpoint.id) {
        closeForm()
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to delete endpoint.')
    }
  }

  async function handleDiscoverModels(endpoint: LlmEndpointResponse) {
    setError(null)
    setDiscoveringId(endpoint.id)
    try {
      const result = await discoverEndpointModels(endpoint.id)
      setDiscoveredByEndpoint((prev) => ({ ...prev, [endpoint.id]: result.models }))
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to discover models.')
    } finally {
      setDiscoveringId(null)
    }
  }

  async function handleSelectDiscoveredModel(endpoint: LlmEndpointResponse, modelId: string) {
    if (editingId === endpoint.id) {
      setForm((f) => ({ ...f, modelId }))
      return
    }

    setError(null)
    try {
      const updated = await updateEndpoint(endpoint.id, {
        name: endpoint.name,
        baseUrl: endpoint.baseUrl,
        apiKey: null,
        modelId,
        isDefault: endpoint.isDefault,
      })
      onEndpointsChange(endpoints.map((ep) => (ep.id === endpoint.id ? updated : ep)))
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to update model.')
    }
  }

  return (
    <div className="space-y-6">
      <div className="flex items-center justify-between">
        <div>
          <h2 className="text-lg font-semibold text-slate-900">LLM Endpoints</h2>
          <p className="text-sm text-slate-500">
            Configure OpenAI-compatible API providers such as freellmapi, Ollama, or OpenAI.
          </p>
        </div>
        <button
          type="button"
          onClick={openCreateForm}
          className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-sm font-medium text-white shadow-xs hover:bg-indigo-700"
        >
          <Plus className="h-4 w-4" />
          New Endpoint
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
              {editingId ? `Edit ${editingEndpoint?.name ?? 'Endpoint'}` : 'Add LLM Endpoint'}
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
              <label htmlFor="ep-name" className="block text-sm font-medium text-slate-700">
                Endpoint Name
              </label>
              <input
                id="ep-name"
                type="text"
                required
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                placeholder="e.g. freellmapi"
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
            </div>

            <div>
              <label htmlFor="ep-model" className="block text-sm font-medium text-slate-700">
                Model ID
              </label>
              <input
                id="ep-model"
                type="text"
                value={form.modelId}
                onChange={(e) => setForm((f) => ({ ...f, modelId: e.target.value }))}
                placeholder="e.g. gpt-4o-mini"
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
            </div>
          </div>

          <div>
            <label htmlFor="ep-baseurl" className="block text-sm font-medium text-slate-700">
              Base URL
            </label>
            <input
              id="ep-baseurl"
              type="url"
              required
              value={form.baseUrl}
              onChange={(e) => setForm((f) => ({ ...f, baseUrl: e.target.value }))}
              placeholder="https://api.example.com/v1"
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
          </div>

          <div>
            <label htmlFor="ep-apikey" className="block text-sm font-medium text-slate-700">
              API Key
            </label>
            <input
              id="ep-apikey"
              type="password"
              value={form.apiKey}
              onChange={(e) => setForm((f) => ({ ...f, apiKey: e.target.value }))}
              placeholder={
                editingId && editingEndpoint?.hasApiKey
                  ? 'Leave blank to keep existing API key'
                  : 'sk-...'
              }
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
          </div>

          <div className="flex items-center justify-between pt-2">
            <label className="inline-flex items-center gap-2 text-sm text-slate-700">
              <input
                type="checkbox"
                checked={form.isDefault}
                onChange={(e) => setForm((f) => ({ ...f, isDefault: e.target.checked }))}
              />
              Set as default endpoint
            </label>
            <button
              type="submit"
              disabled={isSaving}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60"
            >
              {isSaving ? 'Saving...' : editingId ? 'Save Endpoint' : 'Create Endpoint'}
            </button>
          </div>
        </form>
      )}

      <div className="space-y-3">
        {endpoints.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
            No LLM endpoints configured yet. Click &ldquo;New Endpoint&rdquo; to add one.
          </div>
        ) : (
          endpoints.map((ep) => {
            const discovered = discoveredByEndpoint[ep.id]
            return (
              <div
                key={ep.id}
                className="space-y-3 rounded-xl border border-slate-200 bg-white p-4 shadow-xs"
              >
                <div className="flex flex-wrap items-center justify-between gap-4">
                  <div className="min-w-0">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-semibold text-slate-900">{ep.name}</span>
                      {ep.isDefault && (
                        <span className="inline-flex items-center gap-1 rounded-full bg-indigo-50 px-2 py-0.5 text-xs font-medium text-indigo-700">
                          <Star className="h-3 w-3" />
                          Default
                        </span>
                      )}
                      {ep.hasApiKey && (
                        <span className="inline-flex items-center gap-1 rounded-full bg-emerald-50 px-2 py-0.5 text-xs font-medium text-emerald-700">
                          <KeyRound className="h-3 w-3" />
                          API Key Set
                        </span>
                      )}
                    </div>
                    <p className="mt-1 truncate text-sm text-slate-600">{ep.baseUrl}</p>
                    <p className="mt-0.5 text-xs text-slate-400">Model: {ep.modelId}</p>
                  </div>

                  <div className="flex items-center gap-2">
                    <button
                      type="button"
                      onClick={() => void handleDiscoverModels(ep)}
                      disabled={discoveringId === ep.id}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-slate-50 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-100 disabled:opacity-60"
                    >
                      <RefreshCw
                        className={`h-3.5 w-3.5 ${discoveringId === ep.id ? 'animate-spin' : ''}`}
                      />
                      Discover Models
                    </button>
                    <button
                      type="button"
                      aria-label={`Edit ${ep.name}`}
                      onClick={() => openEditForm(ep)}
                      className="rounded-lg border border-slate-200 p-2 text-slate-600 hover:bg-slate-50 hover:text-slate-900"
                    >
                      <Pencil className="h-4 w-4" />
                    </button>
                    <button
                      type="button"
                      aria-label={`Delete ${ep.name}`}
                      onClick={() => void handleDelete(ep)}
                      className="rounded-lg border border-slate-200 p-2 text-slate-500 hover:border-red-200 hover:bg-red-50 hover:text-red-600"
                    >
                      <Trash2 className="h-4 w-4" />
                    </button>
                  </div>
                </div>

                {discovered && (
                  <div className="border-t border-slate-100 pt-3">
                    <span className="block text-xs font-medium text-slate-500">
                      Discovered Models (click to select):
                    </span>
                    {discovered.length === 0 ? (
                      <p className="mt-1 text-xs text-slate-400">No models returned.</p>
                    ) : (
                      <div className="mt-2 flex flex-wrap gap-1.5">
                        {discovered.map((model) => (
                          <button
                            key={model}
                            type="button"
                            onClick={() => void handleSelectDiscoveredModel(ep, model)}
                            className={`rounded-md border px-2.5 py-1 text-xs font-medium transition ${
                              ep.modelId === model
                                ? 'border-indigo-600 bg-indigo-50 text-indigo-700'
                                : 'border-slate-200 bg-slate-50 text-slate-700 hover:bg-slate-100'
                            }`}
                          >
                            {model}
                          </button>
                        ))}
                      </div>
                    )}
                  </div>
                )}
              </div>
            )
          })
        )}
      </div>
    </div>
  )
}
