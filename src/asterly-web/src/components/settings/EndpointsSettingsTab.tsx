import { useState, type FormEvent } from 'react'
import { KeyRound, Pencil, Plus, RefreshCw, Star, Trash2 } from 'lucide-react'
import { useLatestValue } from '../../hooks/useLatestValue'
import {
  createEndpoint,
  deleteEndpoint,
  discoverEndpointModels,
  updateEndpoint,
} from '../../api/client'
import { SecretUnreadableBadge } from './SecretUnreadableBadge'
import { SettingsFormDialog } from './SettingsFormDialog'
import { serializeForm } from './settingsFormDirty'
import { findDuplicateName, getDuplicateNameIds } from './settingsValidation'
import useFieldError, { fieldErrorProps, type FieldErrorRule } from './settingsFieldError'
import { FieldErrorText } from './FieldErrorText'
import { REMEMBERED_VERDICT_NOTE, withRememberedNote } from './rememberedVerdict'
import { useConfirm } from '../ui/ConfirmDialog/useConfirm'
import type {
  BotResponse,
  LlmEndpointResponse,
  LlmEndpointUpsertRequest,
  LlmProviderDescriptor,
  LlmProviderKind,
} from '../../types/api'

const PROVIDER_CATALOG: Record<LlmProviderKind, LlmProviderDescriptor> = {
  OpenAiCompatible: {
    id: 'OpenAiCompatible',
    displayName: 'OpenAI / Compatible',
    defaultBaseUrl: 'https://api.openai.com/v1',
    requiresApiKey: true,
    requiresApiVersion: false,
    defaultApiVersion: null,
    modelIdLabel: 'Model ID',
    defaultModelPlaceholder: 'gpt-4o-mini',
    supportsModelDiscovery: true,
  },
  AzureOpenAI: {
    id: 'AzureOpenAI',
    displayName: 'Azure OpenAI',
    defaultBaseUrl: 'https://your-resource.openai.azure.com',
    requiresApiKey: true,
    requiresApiVersion: true,
    defaultApiVersion: '2024-10-21',
    modelIdLabel: 'Deployment Name',
    defaultModelPlaceholder: 'gpt-4o',
    supportsModelDiscovery: true,
  },
  Anthropic: {
    id: 'Anthropic',
    displayName: 'Anthropic (Claude)',
    defaultBaseUrl: 'https://api.anthropic.com',
    requiresApiKey: true,
    requiresApiVersion: false,
    defaultApiVersion: null,
    modelIdLabel: 'Model ID',
    defaultModelPlaceholder: 'claude-sonnet-4-20250514',
    supportsModelDiscovery: true,
  },
  GoogleGemini: {
    id: 'GoogleGemini',
    displayName: 'Google Gemini',
    defaultBaseUrl: 'https://generativelanguage.googleapis.com',
    requiresApiKey: true,
    requiresApiVersion: false,
    defaultApiVersion: null,
    modelIdLabel: 'Model ID',
    defaultModelPlaceholder: 'gemini-2.5-flash',
    supportsModelDiscovery: true,
  },
  Ollama: {
    id: 'Ollama',
    displayName: 'Ollama (Native)',
    defaultBaseUrl: 'http://localhost:11434',
    requiresApiKey: false,
    requiresApiVersion: false,
    defaultApiVersion: null,
    modelIdLabel: 'Model Name',
    defaultModelPlaceholder: 'llama3.2',
    supportsModelDiscovery: true,
  },
}

/**
 * #955: a key that was rejected upstream stays flagged for this install, so the row cannot fall back to the greenest
 * possible signal ("API Key Set") after a reload. Like #954's plugin outcome, only the fact is stored - here a
 * timestamp, never the key. A rejected key is almost always an expired key, so the when is worth keeping: the badge
 * can say how stale the evidence is instead of asserting a present-tense failure.
 */
const REJECTED_KEY_PREFIX = 'endpoint-key-rejected-'

/** Epoch ms of the last rejection, or undefined when nothing has been observed in this browser. */
function readStoredRejection(endpointId: string): number | undefined {
  try {
    const stored = Number(localStorage.getItem(`${REJECTED_KEY_PREFIX}${endpointId}`))
    // A corrupt or out-of-range value would render as "Invalid Date" in the tooltip, so it counts as unknown.
    return Number.isFinite(stored) && stored > 0 && !Number.isNaN(new Date(stored).getTime()) ? stored : undefined
  } catch {
    // Storage unavailable: the rejection is known for this visit only.
    return undefined
  }
}

function writeStoredRejection(endpointId: string, at: number) {
  try {
    localStorage.setItem(`${REJECTED_KEY_PREFIX}${endpointId}`, String(at))
  } catch {
    /* storage unavailable: nothing to remember past this visit */
  }
}

function clearStoredRejection(endpointId: string) {
  try {
    localStorage.removeItem(`${REJECTED_KEY_PREFIX}${endpointId}`)
  } catch {
    /* storage unavailable: nothing to forget */
  }
}

/**
 * When the rejection was observed, worded for the badge's tooltip. #959: the same badge text is shown whether the
 * rejection was seen in this visit or only remembered from an earlier one, so the tooltip has to say which - and
 * that a remembered one is keyed to the address the app was opened on.
 */
function formatRejectedAt(at: number): string {
  return new Date(at).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
}

function rejectedTitle(at: number): string {
  return `The last model discovery request was rejected by the endpoint on ${formatRejectedAt(at)}; re-test it with Discover Models.`
}

/**
 * Local servers (LM Studio, vLLM, a gateway on this machine) commonly run without an API key.
 *
 * This is a display rule for the "API key missing" badge, not the egress policy: the authoritative private-address
 * classifier is `settingsLocks.ts` / `McpCommandPolicy.cs` (#942/#947/#950), which also knows `fe80::/10`,
 * `100.64.0.0/10` and the full `*.localhost` suffix. Deliberately not reused here: an endpoint reachable only over
 * CGNAT or link-local is still a remote provider whose key the user has to supply, so suppressing the badge for it
 * would hide a real omission. Keeping the two lists separate is the decision; changing either one is a product call.
 */
function isLocalUrl(url: string): boolean {
  try {
    const host = new URL(url).hostname
    return host === 'localhost' || host === '127.0.0.1' || host === '[::1]' || host.endsWith('.localhost')
  } catch {
    return false
  }
}

function isUpstreamCredentialRejection(error: unknown): boolean {
  return (
    error instanceof Error &&
    'status' in error &&
    error.status === 502 &&
    /^Upstream endpoint returned HTTP (401|403)\.$/.test(error.message)
  )
}

const PROVIDER_OPTIONS = Object.values(PROVIDER_CATALOG)

interface EndpointFormState {
  name: string
  provider: LlmProviderKind
  baseUrl: string
  apiKey: string
  clearApiKey: boolean
  modelId: string
  apiVersion: string
  isDefault: boolean
  /** Empty = inherit the global budget, 0 = unlimited. */
  maxTokensPerRun: string
}

function emptyEndpointForm(): EndpointFormState {
  return {
    name: '',
    provider: 'OpenAiCompatible',
    baseUrl: '',
    apiKey: '',
    clearApiKey: false,
    modelId: '',
    apiVersion: '',
    isDefault: false,
    maxTokensPerRun: '',
  }
}

function endpointToForm(endpoint: LlmEndpointResponse): EndpointFormState {
  const provider = endpoint.provider ?? 'OpenAiCompatible'
  return {
    name: endpoint.name,
    provider,
    baseUrl: endpoint.baseUrl,
    apiKey: '',
    clearApiKey: false,
    modelId: endpoint.modelId,
    apiVersion: endpoint.apiVersion ?? PROVIDER_CATALOG[provider].defaultApiVersion ?? '',
    isDefault: endpoint.isDefault,
    maxTokensPerRun: endpoint.maxTokensPerRun === null || endpoint.maxTokensPerRun === undefined ? '' : String(endpoint.maxTokensPerRun),
  }
}

export interface EndpointsSettingsTabProps {
  endpoints: LlmEndpointResponse[]
  onEndpointsChange: (endpoints: LlmEndpointResponse[]) => void
  /** Bots, so the delete confirmation can name the ones that lose their endpoint. */
  bots?: BotResponse[]
  onBotsChange?: (bots: BotResponse[]) => void
}

/**
 * Which input a rejected endpoint save belongs to: the local duplicate check and
 * the server both name the field in their message, so the message can follow it.
 */
const ENDPOINT_FIELD_ERROR_RULES: FieldErrorRule[] = [
  { fieldId: 'ep-name', pattern: /already exists|Endpoint name is required/i },
  { fieldId: 'ep-baseurl', pattern: /BaseUrl/i },
  { fieldId: 'ep-max-tokens', pattern: /MaxTokensPerRun/i },
]

export function EndpointsSettingsTab({
  endpoints,
  onEndpointsChange,
  bots = [],
  onBotsChange,
}: EndpointsSettingsTabProps) {
  const confirm = useConfirm()
  // Issue 717: the confirm `action` runs whenever the user answers, possibly after a
  // refresh replaced these lists; the write-back must resolve against the latest ones.
  const endpointsRef = useLatestValue(endpoints)
  const botsRef = useLatestValue(bots)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [isFormOpen, setIsFormOpen] = useState(false)
  const [form, setForm] = useState<EndpointFormState>(() => emptyEndpointForm())
  const [isSaving, setIsSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [discoveringId, setDiscoveringId] = useState<string | null>(null)
  const [discoveredByEndpoint, setDiscoveredByEndpoint] = useState<Record<string, string[]>>({})
  const [rejectedKeyAtByEndpoint, setRejectedKeyAtByEndpoint] = useState<Record<string, number>>({})
  const [notice, setNotice] = useState<string | null>(null)

  const fieldError = useFieldError(error, ENDPOINT_FIELD_ERROR_RULES)

  const editingEndpoint = editingId ? endpoints.find((e) => e.id === editingId) ?? null : null
  const duplicateNameIds = getDuplicateNameIds(endpoints)

  /**
   * When this endpoint's stored key was last rejected, and whether that came from this visit or only from memory.
   * Read during render, like `useTurboBannerHidden`: an effect would flash "API Key Set" for one frame on a row this
   * browser already knows is bad.
   */
  function rejectedFor(endpointId: string): { at: number; remembered: boolean } | undefined {
    const inThisVisit = rejectedKeyAtByEndpoint[endpointId]
    if (inThisVisit !== undefined) return { at: inThisVisit, remembered: false }
    const stored = readStoredRejection(endpointId)
    return stored === undefined ? undefined : { at: stored, remembered: true }
  }

  function clearRejectedKey(endpointId: string) {
    clearStoredRejection(endpointId)
    setRejectedKeyAtByEndpoint((previous) => {
      if (previous[endpointId] === undefined) return previous
      const next = { ...previous }
      delete next[endpointId]
      return next
    })
  }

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
    // aria-disabled keeps focus on the button while saving, so a second activation is ignored here (issue 409).
    if (isSaving) return
    setError(null)

    const trimmedName = form.name.trim()
    const duplicateEndpoint = findDuplicateName(endpoints, trimmedName, editingId)
    if (duplicateEndpoint) {
      setError(`An endpoint named "${duplicateEndpoint.name}" already exists. Edit that endpoint or choose a unique name.`)
      return
    }

    setIsSaving(true)
    const trimmedKey = form.apiKey.trim()
    const descriptor = PROVIDER_CATALOG[form.provider]
    const payload: LlmEndpointUpsertRequest = {
      name: trimmedName,
      provider: form.provider,
      baseUrl: form.baseUrl.trim(),
      apiKey: editingId
        ? form.clearApiKey
          ? ''
          : trimmedKey || null
        : trimmedKey,
      modelId: form.modelId.trim() || null,
      apiVersion: descriptor.requiresApiVersion
        ? form.apiVersion.trim() || descriptor.defaultApiVersion
        : null,
      isDefault: form.isDefault,
      maxTokensPerRun: form.maxTokensPerRun.trim() === '' ? -1 : Math.max(0, Math.floor(Number(form.maxTokensPerRun) || 0)),
    }

    try {
      if (editingId) {
        const updated = await updateEndpoint(editingId, payload)
        clearRejectedKey(editingId)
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
    const dependents = bots.filter((bot) => bot.llmEndpointId === endpoint.id)
    const promisedDependents = dependents.length
    await confirm({
      title: `Delete the endpoint ${endpoint.name}?`,
      message: `${endpoint.name} is removed and its stored key is lost with it.`,
      details:
        dependents.length > 0
          ? [
              `${dependents.length} ${dependents.length === 1 ? 'bot is' : 'bots are'} left without an endpoint: ${
                dependents.map((bot) => `@${bot.name}`).join(', ')
              }.`,
            ]
          : undefined,
      confirmLabel: 'Delete endpoint',
      action: async () => {
        setError(null)
        setNotice(null)
        try {
          await deleteEndpoint(endpoint.id)
          // #955: a deleted endpoint must not leave its rejection in storage for an id that no longer exists.
          clearRejectedKey(endpoint.id)
          const currentEndpoints = endpointsRef.current
          const currentBots = botsRef.current
          onEndpointsChange(currentEndpoints.filter((ep) => ep.id !== endpoint.id))
          const orphaned = currentBots.filter((bot) => bot.llmEndpointId === endpoint.id)
          // Issue 731: the dialog named the bots bound when it opened; `orphaned` is the
          // set that actually loses the endpoint, so report the gap instead of letting a
          // bot deleted elsewhere silently shrink the promise.
          const diff = promisedDependents - orphaned.length
          if (diff !== 0) {
            const lost = `${orphaned.length} ${orphaned.length === 1 ? 'bot lost its' : 'bots lost their'}`
            setNotice(
              diff > 0
                ? orphaned.length === 0
                  ? `${promisedDependents} ${promisedDependents === 1 ? 'bot was' : 'bots were'} already deleted elsewhere, so nothing was unbound.`
                  : `${diff} of the ${promisedDependents} ${promisedDependents === 1 ? 'bot' : 'bots'} named had already been deleted elsewhere; ${lost} endpoint.`
                : `${-diff} more ${-diff === 1 ? 'bot was' : 'bots were'} bound to it after this dialog opened; ${lost} endpoint.`,
            )
          }
          if (orphaned.length > 0) {
            onBotsChange?.(
              currentBots.map((bot) => (bot.llmEndpointId === endpoint.id ? { ...bot, llmEndpointId: null } : bot)),
            )
          }
          if (editingId === endpoint.id) {
            closeForm()
          }
        } catch (err) {
          setError(err instanceof Error ? err.message : 'Failed to delete endpoint.')
          // Nothing was removed, so the mismatch above never happened either.
          setNotice(null)
        }
      },
    })
  }

  async function handleDiscoverModels(endpoint: LlmEndpointResponse) {
    setError(null)
    setDiscoveringId(endpoint.id)
    try {
      const result = await discoverEndpointModels(endpoint.id)
      setDiscoveredByEndpoint((prev) => ({ ...prev, [endpoint.id]: result.models }))
      clearRejectedKey(endpoint.id)
    } catch (err) {
      const provider = PROVIDER_CATALOG[endpoint.provider ?? 'OpenAiCompatible']
      if (
        endpoint.hasApiKey &&
        !endpoint.secretUnreadable &&
        provider?.requiresApiKey &&
        isUpstreamCredentialRejection(err)
      ) {
        const rejectedAt = Date.now()
        writeStoredRejection(endpoint.id, rejectedAt)
        setRejectedKeyAtByEndpoint((previous) => ({ ...previous, [endpoint.id]: rejectedAt }))
      }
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

    const activeDescriptor = PROVIDER_CATALOG[form.provider]

    function handleProviderChange(nextProvider: LlmProviderKind) {
      setForm((prev) => {
        const prevDefaultUrl = PROVIDER_CATALOG[prev.provider].defaultBaseUrl
        const nextDescriptor = PROVIDER_CATALOG[nextProvider]
        const shouldUpdateUrl =
          !prev.baseUrl.trim() || prev.baseUrl.trim() === prevDefaultUrl
        return {
          ...prev,
          provider: nextProvider,
          baseUrl: shouldUpdateUrl ? nextDescriptor.defaultBaseUrl : prev.baseUrl,
          apiVersion: nextDescriptor.requiresApiVersion
            ? prev.apiVersion || nextDescriptor.defaultApiVersion || ''
            : '',
        }
      })
    }

    return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-semibold text-slate-900">LLM Endpoints</h2>
          <p className="text-sm text-slate-500">
            Configure OpenAI-compatible, Azure OpenAI, Anthropic, Google Gemini, or Ollama providers.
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

      {!isFormOpen && error && (
        <div
          role="alert"
          className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
        >
          {error}
        </div>
      )}

      {/* Issue 731: the dialog lists the bots that lose their endpoint; if that set
          changed before the answer, the action says how many actually lost it. */}
      {!isFormOpen && notice && (
        <div
          role="status"
          className="rounded-lg border border-amber-200 bg-amber-50 px-4 py-2.5 text-sm text-amber-900"
        >
          {notice}
        </div>
      )}

      {isFormOpen && (
        <SettingsFormDialog
          open
          title={editingId ? `Edit ${editingEndpoint?.name ?? 'Endpoint'}` : 'Add LLM Endpoint'}
          onClose={closeForm}
          dirtyValue={serializeForm(form)}
          formKey={editingId ?? 'new'}
          error={error}
        >
          <form onSubmit={handleSubmit} className="space-y-4">
              <div className="grid gap-4 sm:grid-cols-3">
            <div>
              <label htmlFor="ep-provider" className="block text-sm font-medium text-slate-700">
                Provider
              </label>
              <select
                id="ep-provider"
                value={form.provider}
                onChange={(e) => handleProviderChange(e.target.value as LlmProviderKind)}
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              >
                {PROVIDER_OPTIONS.map((p) => (
                  <option key={p.id} value={p.id}>
                    {p.displayName}
                  </option>
                ))}
              </select>
            </div>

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
                {...fieldErrorProps('ep-name', fieldError)}
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
              <FieldErrorText fieldId="ep-name" error={fieldError} />
            </div>

            <div>
              <label htmlFor="ep-model" className="block text-sm font-medium text-slate-700">
                {activeDescriptor.modelIdLabel}
              </label>
              <input
                id="ep-model"
                type="text"
                value={form.modelId}
                onChange={(e) => setForm((f) => ({ ...f, modelId: e.target.value }))}
                placeholder={activeDescriptor.defaultModelPlaceholder}
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
            </div>
          </div>

          <div className={activeDescriptor.requiresApiVersion ? 'grid gap-4 sm:grid-cols-3' : ''}>
            <div className={activeDescriptor.requiresApiVersion ? 'sm:col-span-2' : ''}>
              <label htmlFor="ep-baseurl" className="block text-sm font-medium text-slate-700">
                Base URL
              </label>
              <input
                id="ep-baseurl"
                type="url"
                required
                value={form.baseUrl}
                onChange={(e) => setForm((f) => ({ ...f, baseUrl: e.target.value }))}
                placeholder={activeDescriptor.defaultBaseUrl}
                {...fieldErrorProps('ep-baseurl', fieldError)}
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
              <FieldErrorText fieldId="ep-baseurl" error={fieldError} />
            </div>

            {activeDescriptor.requiresApiVersion && (
              <div>
                <label htmlFor="ep-apiversion" className="block text-sm font-medium text-slate-700">
                  API Version
                </label>
                <input
                  id="ep-apiversion"
                  type="text"
                  value={form.apiVersion}
                  onChange={(e) => setForm((f) => ({ ...f, apiVersion: e.target.value }))}
                  placeholder={activeDescriptor.defaultApiVersion ?? '2024-10-21'}
                  className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                />
              </div>
            )}
          </div>

          <div>
            <label htmlFor="ep-max-tokens" className="block text-sm font-medium text-slate-700">
              Max Tokens per Run
            </label>
            <input
              id="ep-max-tokens"
              type="number"
              min={0}
              value={form.maxTokensPerRun}
              placeholder="Default"
              {...fieldErrorProps('ep-max-tokens', fieldError, 'ep-max-tokens-help')}
              onChange={(e) => setForm((f) => ({ ...f, maxTokensPerRun: e.target.value }))}
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
            <p id="ep-max-tokens-help" className="mt-1 text-xs text-slate-500">0 = unlimited, empty = use the default (Limits:MaxTokensPerRun). A room can override it.</p>
            <FieldErrorText fieldId="ep-max-tokens" error={fieldError} />
          </div>

          <div>
            <label htmlFor="ep-apikey" className="block text-sm font-medium text-slate-700">
              API Key {!activeDescriptor.requiresApiKey && <span className="font-normal text-slate-400">(optional)</span>}
            </label>
            <input
              id="ep-apikey"
              type="password"
              value={form.apiKey}
              disabled={form.clearApiKey}
              onChange={(e) => setForm((f) => ({ ...f, apiKey: e.target.value, clearApiKey: false }))}
              placeholder={
                editingId && editingEndpoint?.secretUnreadable
                  ? 'Stored key cannot be decrypted: re-enter API key'
                  : editingId && editingEndpoint?.hasApiKey
                  ? 'Leave blank to keep existing API key'
                  : activeDescriptor.requiresApiKey
                    ? 'Enter API key...'
                    : 'Optional for local Ollama'
              }
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none disabled:bg-slate-100"
            />
            {editingId && editingEndpoint?.hasApiKey && (
              <label className="mt-1.5 inline-flex items-center gap-2 text-xs text-slate-600">
                <input
                  type="checkbox"
                  checked={form.clearApiKey}
                  onChange={(e) =>
                    setForm((f) => ({
                      ...f,
                      clearApiKey: e.target.checked,
                      apiKey: e.target.checked ? '' : f.apiKey,
                    }))
                  }
                  className="rounded border-slate-300 text-indigo-600 focus:ring-indigo-500"
                />
                Clear existing API key
              </label>
            )}
          </div>

          <div className="flex flex-wrap items-center justify-between gap-3 pt-2">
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
              aria-disabled={isSaving || undefined}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60 aria-disabled:opacity-60"
            >
              {isSaving ? 'Saving...' : editingId ? 'Save Endpoint' : 'Create Endpoint'}
            </button>
          </div>
        </form>
        </SettingsFormDialog>
      )}

      <div className="space-y-3">
        {endpoints.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
            No LLM endpoints configured yet. Click &ldquo;New Endpoint&rdquo; to add one.
          </div>
        ) : (
          endpoints.map((ep) => {
            const discovered = discoveredByEndpoint[ep.id]
            // #955: red badge, green badge and the tooltip's date come from one lookup, so a reload cannot show
            // "API Key Set" for a key this browser has seen rejected. #959 adds where that fact came from: a badge
            // restored from storage is true of an earlier visit, not of this one.
            const rejected = rejectedFor(ep.id)
            return (
              <div
                key={ep.id}
                className="space-y-3 rounded-xl border border-slate-200 bg-white p-4 shadow-xs"
              >
                <div className="flex flex-wrap items-center justify-between gap-4">
                  <div className="min-w-0">
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="font-semibold text-slate-900">{ep.name}</span>
                      {duplicateNameIds.has(ep.id) && (
                        <span
                          title="Rename this endpoint or edit the other endpoint with the same name."
                          className="rounded-full bg-amber-100 px-2 py-0.5 text-xs font-medium text-amber-800"
                        >
                          Duplicate name
                        </span>
                      )}
                      <span className="inline-flex items-center rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-700">
                        {PROVIDER_CATALOG[ep.provider ?? 'OpenAiCompatible']?.displayName ?? ep.provider}
                      </span>
                      {ep.isDefault && (
                        <span className="inline-flex items-center gap-1 rounded-full bg-indigo-50 px-2 py-0.5 text-xs font-medium text-indigo-700">
                          <Star className="h-3 w-3" />
                          Default
                        </span>
                      )}
                      {ep.secretUnreadable && <SecretUnreadableBadge label="Unreadable key: re-enter API key" />}
                      {ep.hasApiKey && !ep.secretUnreadable && rejected !== undefined && (
                        <span
                          role="status"
                          title={withRememberedNote(rejectedTitle(rejected.at), rejected.remembered)}
                          className="inline-flex items-center gap-1 rounded-full bg-red-100 px-2 py-0.5 text-xs font-medium text-red-800"
                        >
                          <KeyRound className="h-3 w-3" />
                          API key rejected
                        </span>
                      )}
                      {ep.hasApiKey && !ep.secretUnreadable && rejected === undefined && (
                        <span className="inline-flex items-center gap-1 rounded-full bg-emerald-50 px-2 py-0.5 text-xs font-medium text-emerald-700">
                          <KeyRound className="h-3 w-3" />
                          API Key Set
                        </span>
                      )}
                      {!ep.hasApiKey && !ep.secretUnreadable && PROVIDER_CATALOG[ep.provider ?? 'OpenAiCompatible']?.requiresApiKey && !isLocalUrl(ep.baseUrl) && (
                        <span className="inline-flex items-center gap-1 rounded-full bg-amber-100 px-2 py-0.5 text-xs font-medium text-amber-800">
                          <KeyRound className="h-3 w-3" />
                          API key missing
                        </span>
                      )}
                    </div>
                    {/* #961 review: the provenance was tooltip-only here, and a native `title` never renders on
                        keyboard focus or touch - so a red badge could be a remembered one with nothing readable
                        saying so. Same sentence the Plugins row uses, so one fact has one wording. */}
                    {ep.hasApiKey && !ep.secretUnreadable && rejected !== undefined && rejected.remembered ? (
                      <p role="status" className="mt-1 text-xs font-medium text-amber-800">
                        {REMEMBERED_VERDICT_NOTE}
                      </p>
                    ) : null}
                    <p className="mt-1 truncate text-sm text-slate-600">{ep.baseUrl}</p>
                    <p className="mt-0.5 text-xs text-slate-400">
                      {PROVIDER_CATALOG[ep.provider ?? 'OpenAiCompatible']?.modelIdLabel ?? 'Model'}: {ep.modelId}
                      {ep.apiVersion ? ` · API Version: ${ep.apiVersion}` : ''}
                      {ep.maxTokensPerRun === 0
                        ? ' · Unlimited tokens per run'
                        : ep.maxTokensPerRun
                          ? ` · ${ep.maxTokensPerRun.toLocaleString('en-US')} tokens per run`
                          : ''}
                    </p>
                  </div>

                  <div className="flex flex-wrap items-center gap-2">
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
                      className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-600 hover:bg-slate-50 hover:text-slate-900"
                    >
                      <Pencil className="h-3.5 w-3.5" />
                      Edit
                    </button>
                    <button
                      type="button"
                      aria-label={`Delete ${ep.name}`}
                      onClick={() => void handleDelete(ep)}
                      className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-500 hover:border-red-200 hover:bg-red-50 hover:text-red-600"
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                      Delete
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
