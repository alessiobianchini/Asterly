import { useEffect, useId, useRef, useState, type FormEvent } from 'react'
import { Pencil, PlugZap, Plus, Trash2 } from 'lucide-react'
import { createPlugin, deletePlugin, testPlugin, updatePlugin } from '../../api/client'
import type { BotResponse, PluginResponse, PluginUpsertRequest } from '../../types/api'
import { pluginTypeByKind, PLUGIN_TYPES, type PluginTypeOption } from './pluginCatalog'
import { SecretUnreadableBadge } from './SecretUnreadableBadge'
import { SettingsFormDialog } from './SettingsFormDialog'
import { serializeForm } from './settingsFormDirty'
import { findDuplicateName, getDuplicateNameIds } from './settingsValidation'
import { useConfirm } from '../ui/ConfirmDialog/useConfirm'
import { useLatestValue } from '../../hooks/useLatestValue'
import { useLockedSettings } from '../../hooks/useLockedSettings'
import { MCP_ALLOWLIST_KEY, describeLockedSetting, describeMcpAllowlist, mcpRefusalKind } from './settingsLocks'
import { REMEMBERED_VERDICT_NOTE, withRememberedNote } from './rememberedVerdict'
import { ManagedSettingBadge, ManagedSettingNote } from './ManagedSettingBadge'

function parseConfigObject(configJson: string): Record<string, unknown> | null {
  try {
    const parsed = JSON.parse(configJson || '{}') as unknown
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return parsed as Record<string, unknown>
    }
    return null
  } catch {
    return null
  }
}

function parseConfigMap(configJson: string): Record<string, string> {
  const parsed = parseConfigObject(configJson)
  if (!parsed) {
    return {}
  }
  const out: Record<string, string> = {}
  for (const [k, v] of Object.entries(parsed)) {
    if (typeof v === 'string') out[k] = v
  }
  return out
}

function updateConfigKey(configJson: string, key: string, value: string): string {
  const parsed = parseConfigObject(configJson)
  if (!parsed) {
    return configJson
  }
  parsed[key] = value
  return JSON.stringify(parsed, null, 2)
}

const SECRET_PLACEHOLDER = '***'

/** The stop message for a command the organization's allowlist excludes (#930). */
const MCP_REFUSAL_ERROR =
  'This MCP command is not in your organization’s allowed list, so it was not saved. Enter one from the list, or an http or https endpoint URL.'

/**
 * The stop message when the address, not the command, is what the policy excludes (#942). Distinct because the
 * advice in `MCP_REFUSAL_ERROR` is un-actionable on an install that bounds egress: pointing the user at "an http or
 * https endpoint URL" when loopback and private URLs are exactly what is refused sends them in a circle.
 */
const MCP_EGRESS_REFUSAL_ERROR =
  'This MCP endpoint addresses this machine or a private network, which your organization does not allow, so it was not saved. Enter a public URL, or one of the allowed commands.'

/**
 * Whether the MCP command policy applies to this kind. The save endpoint checks it case-insensitively and treats an
 * empty kind as MCP (`PluginsEndpoints.cs:41-43`), so the editor mirrors both - gating a `builtin:*` kind would warn
 * about a save the endpoint never policy-checks (#930).
 */
function mcpPolicyAppliesTo(kind: string): boolean {
  return (kind.trim() || 'MCP').toLowerCase() === 'mcp'
}

// Mirrors PluginConfigHelper.IsSecretKey on the server, so the JSON view hides exactly what the API redacts.
function isSecretConfigKey(key: string): boolean {
  const k = key.toLowerCase()
  return (
    ['token', 'secret', 'password', 'apikey', 'api_key', 'credential', 'connectionstring'].some((p) => k.includes(p)) ||
    k === 'pat' ||
    k === 'authorization'
  )
}

// The Config JSON textarea shows secrets as *** so a typed token is not readable on screen (issue 282). The real value
// stays in the form state; the masked fields above are where it is typed.
function maskConfigSecrets(configJson: string): string {
  const parsed = parseConfigObject(configJson)
  if (!parsed) {
    return configJson
  }
  let changed = false
  for (const [key, value] of Object.entries(parsed)) {
    if (isSecretConfigKey(key) && typeof value === 'string' && value !== '' && value !== SECRET_PLACEHOLDER) {
      parsed[key] = SECRET_PLACEHOLDER
      changed = true
    }
  }
  return changed ? JSON.stringify(parsed, null, 2) : configJson
}

// A *** left in the edited text means "keep the value held in the form" (a typed token, or the server's own ***).
function unmaskConfigSecrets(edited: string, current: string): string {
  const parsedEdited = parseConfigObject(edited)
  const parsedCurrent = parseConfigObject(current)
  if (!parsedEdited || !parsedCurrent) {
    return edited
  }
  let changed = false
  for (const [key, value] of Object.entries(parsedEdited)) {
    const held = parsedCurrent[key]
    if (isSecretConfigKey(key) && value === SECRET_PLACEHOLDER && typeof held === 'string') {
      parsedEdited[key] = held
      changed = true
    }
  }
  return changed ? JSON.stringify(parsedEdited, null, 2) : edited
}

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
    kind: '',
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
  /** Used to warn when enabled bots depend on a plugin that is disabled or failing its test. */
  bots?: BotResponse[]
}

function boundKeysOf(bot: BotResponse): Set<string> {
  const keys = new Set<string>()
  for (const json of [bot.pluginBindingsJson, bot.mcpServerIdsJson]) {
    try {
      const parsed: unknown = JSON.parse(json)
      if (Array.isArray(parsed)) parsed.forEach((k) => typeof k === 'string' && keys.add(k))
    } catch {
      // Malformed binding JSON binds nothing.
    }
  }
  return keys
}

// #954: the outcome of the last connection test is kept per plugin for this install, so a plugin that failed its
// last test still reads as failed after a reload instead of falling back to "Not tested". Only the pass/fail bit is
// stored - never the server's message. That message goes through SecretRedactor (`PluginsEndpoints.cs:155,160`) but
// is still provider/exception text, and plain-text browser storage is not where an endpoint or credential fragment
// belongs. The cost is that after a reload the row says *that* it failed, not what it said.
// #959 adds the second half of that cost: browser storage is partitioned per origin, so "this install" means "the
// address this app was opened on". A remembered outcome is therefore labelled as remembered wherever it is shown.
const TEST_OUTCOME_PREFIX = 'plugin-test-outcome-'

function readStoredOutcome(pluginId: string): { ok: boolean; remembered: true } | undefined {
  try {
    const stored = localStorage.getItem(`${TEST_OUTCOME_PREFIX}${pluginId}`)
    return stored === '1' ? { ok: true, remembered: true } : stored === '0' ? { ok: false, remembered: true } : undefined
  } catch {
    // Storage unavailable: the outcome is known for this visit only.
    return undefined
  }
}

function writeStoredOutcome(pluginId: string, ok: boolean) {
  try {
    localStorage.setItem(`${TEST_OUTCOME_PREFIX}${pluginId}`, ok ? '1' : '0')
  } catch {
    /* storage unavailable: nothing to remember past this visit */
  }
}

function outcomeFor(
  plugin: PluginResponse,
  sessionResults: Record<string, { ok: boolean; message: string }>,
): { ok: boolean; message?: string; remembered: boolean } | undefined {
  const inThisVisit = sessionResults[plugin.id]
  if (inThisVisit) return { ...inThisVisit, remembered: false }
  const stored = readStoredOutcome(plugin.id)
  return stored && { ...stored, remembered: true }
}

function clearStoredOutcome(pluginId: string) {
  try {
    localStorage.removeItem(`${TEST_OUTCOME_PREFIX}${pluginId}`)
  } catch {
    /* storage unavailable: nothing to forget */
  }
}

function PluginStatusDot({ plugin, result }: { plugin: PluginResponse; result?: { ok: boolean; remembered?: boolean } }) {
  const state = !plugin.isEnabled ? { label: 'Disabled', color: 'bg-slate-400', title: 'Disabled' }
    : result?.ok === false ? { label: 'Last test failed', color: 'bg-red-500', title: 'This plugin failed its last connection test.' }
      : result?.ok ? { label: 'Last test passed', color: 'bg-emerald-500', title: 'This plugin passed its last connection test.' }
        : { label: 'Not tested', color: 'bg-amber-400', title: 'No connection test has run since Asterly opened.' }
  // The accessible name stays the short state (#954 tests match it); the sentence behind it, and where it came from,
  // is the tooltip (#959: a remembered failure must not read as one observed in this visit).
  const title = result?.remembered ? withRememberedNote(state.title, true) : state.title
  return (
    <span role="img" aria-label={state.label} title={title} className={`inline-block h-2.5 w-2.5 shrink-0 rounded-full ${state.color}`} />
  )
}

export function PluginsSettingsTab({ plugins, onPluginsChange, bots = [] }: PluginsSettingsTabProps) {
  const confirm = useConfirm()
  // Issue 717: the confirm `action` runs whenever the user answers, possibly after a
  // refresh replaced `plugins`; the write-back must resolve against the latest list.
  const pluginsRef = useLatestValue(plugins)
  const botsRef = useLatestValue(bots)
  // #930: the organization's MCP command allowlist. The plugin form writes `endpointOrCommand`, and the save endpoint
  // refuses a command outside that list with a bare 400, so the editor reads the same list the enforcement compares
  // against and says so before the user fills in the whole form. `mcpAllowedCommands` is null when nothing is locked,
  // which keeps every field quiet - a lock the backend never set must not be advertised.
  const {
    mcpAllowedCommands,
    mcpEgressRestricted,
    isLocked,
    pending: locksPending,
    failed: locksFailed,
    retry: retryLocks,
  } = useLockedSettings()
  const allowlistLocked = isLocked(MCP_ALLOWLIST_KEY) || mcpAllowedCommands !== null
  // Which refusal copy to render for one value. The allowlist is the fact and `allowlistLocked` only the label: an
  // install that locks the key publishes a list, and `mcpRefusalKind` stays as permissive as the server, so
  // a null list refuses nothing and never warns (#930, review finding 2).
  const mcpRefusal = (kind: string, value: string) =>
    mcpPolicyAppliesTo(kind) && mcpRefusalKind(value, mcpAllowedCommands, mcpEgressRestricted) !== null
  // The stop message for the rule that actually fired (#942): a command refusal sends the user to the allowlist, an
  // address refusal sends them to a public URL, and the one message that offered a URL to both was un-actionable.
  const mcpRefusalError = (value: string) =>
    mcpRefusalKind(value, mcpAllowedCommands, mcpEgressRestricted) === 'endpoint'
      ? MCP_EGRESS_REFUSAL_ERROR
      : MCP_REFUSAL_ERROR
  const mcpEndpointHintId = useId()
  // #930 (UX spec 2): the refusal is said when the value is *settled* - on blur or on submit - never on every
  // keystroke, because `np` becomes `npx` and a half-typed command has no way to satisfy the message. Typing resets
  // it, so the warning cannot go stale about a value the user has already changed.
  const [mcpEndpointValidated, setMcpEndpointValidated] = useState(false)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [isFormOpen, setIsFormOpen] = useState(false)
  const [form, setForm] = useState<PluginFormState>(() => emptyPluginForm())
  const [isSaving, setIsSaving] = useState(false)
  const [testingId, setTestingId] = useState<string | null>(null)
  const [testResults, setTestResults] = useState<Record<string, { ok: boolean; message: string }>>({})
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const nameInputRef = useRef<HTMLInputElement>(null)
  const focusNameRef = useRef(false)

  // The type chooser replaces the fields it just revealed, so the focused radio
  // would vanish with it; move the caret to the next thing the user must fill in.
  useEffect(() => {
    if (!focusNameRef.current) return
    focusNameRef.current = false
    nameInputRef.current?.focus()
  })

  const editingPlugin = editingId ? plugins.find((p) => p.id === editingId) ?? null : null
  const isCreating = !editingId
  // The kind the save endpoint policy-checks. POST turns a blank kind into mcp (`PluginsEndpoints.cs:41,53`); PUT
  // keeps the stored one (`:85,99-102`), which is what an edit with a cleared field sends. A `builtin:*` plugin
  // therefore never enters the check, in either route (#930, review finding 2).
  const policyKind = form.kind.trim() || editingPlugin?.kind || 'MCP'
  // The refusal for the value in the field, said only once the value is settled (blur or submit), and the hint that
  // replaces it while the user is still typing (#930, UX spec 1-2).
  const endpointRefused = mcpRefusal(policyKind, form.endpointOrCommand)
  const endpointRefusalShown = endpointRefused && mcpEndpointValidated
  const endpointHint = describeMcpAllowlist(mcpAllowedCommands, mcpEgressRestricted)
  // The settled refusal, in the words of the rule that gave it (#942). Kept shorter than the submit-time message
  // because it sits inline under the field, next to the value the user is already looking at.
  const endpointRefusalText =
    mcpRefusalKind(form.endpointOrCommand, mcpAllowedCommands, mcpEgressRestricted) === 'endpoint'
      ? 'This endpoint addresses this machine or a private network, which your organization does not allow.'
      : 'This command is not in your organization’s allowed list, so saving would be refused.'
  // `aria-describedby` may only point at a container that actually says something: an empty description adds a
  // meaningless reference to the field's accessible description (#930, review finding 2).
  const mcpHintHasContent =
    allowlistLocked || locksPending || locksFailed || endpointRefusalShown || endpointHint !== ''
  const selectedType: PluginTypeOption | undefined = pluginTypeByKind(form.kind)
  const duplicateNameIds = getDuplicateNameIds(plugins)
  const dependentBotsIn = (botList: BotResponse[], plugin: PluginResponse) =>
    botList.filter((b) => b.isEnabled && (boundKeysOf(b).has(plugin.id) || boundKeysOf(b).has(plugin.name)))
  const dependentBots = (plugin: PluginResponse) => dependentBotsIn(bots, plugin)

  function openCreateForm() {
    setEditingId(null)
    setForm(emptyPluginForm())
    setError(null)
    setMcpEndpointValidated(false)
    setIsFormOpen(true)
  }

  function openEditForm(plugin: PluginResponse) {
    setEditingId(plugin.id)
    setForm(pluginToForm(plugin))
    setError(null)
    setMcpEndpointValidated(false)
    setIsFormOpen(true)
  }

  function closeForm() {
    setIsFormOpen(false)
    setEditingId(null)
    setError(null)
    setMcpEndpointValidated(false)
  }

  function handleKindChange(nextKind: string) {
    if (!editingId && nextKind) {
      focusNameRef.current = true
    }
    setForm((prev) => {
      if (editingId) {
        return { ...prev, kind: nextKind }
      }
      const prevPreset = pluginTypeByKind(prev.kind)
      const nextPreset = pluginTypeByKind(nextKind)
      if (!nextPreset) {
        return { ...prev, kind: nextKind }
      }

      const shouldReplaceName = !prev.name.trim() || prev.name === prevPreset?.defaultName
      const shouldReplaceEndpoint =
        !prev.endpointOrCommand.trim() || prev.endpointOrCommand === prevPreset?.defaultEndpointOrCommand
      const shouldReplaceConfig =
        !prev.configJson.trim() ||
        prev.configJson.trim() === '{}' ||
        prev.configJson === prevPreset?.defaultConfigJson
      return {
        ...prev,
        kind: nextKind,
        name: shouldReplaceName ? nextPreset.defaultName : prev.name,
        endpointOrCommand: shouldReplaceEndpoint
          ? nextPreset.defaultEndpointOrCommand
          : prev.endpointOrCommand,
        configJson: shouldReplaceConfig ? nextPreset.defaultConfigJson : prev.configJson,
      }
    })
  }

  async function handleSubmit(e: FormEvent) {
    e.preventDefault()
    // aria-disabled keeps focus on the button while saving, so a second activation is ignored here (issue 409).
    if (isSaving) return
    setError(null)

    const trimmedName = form.name.trim()
    if (!editingId && !form.kind) {
      setError('Choose a plugin type before saving.')
      return
    }
    const duplicatePlugin = findDuplicateName(plugins, trimmedName, editingId)
    if (duplicatePlugin) {
      setError(`A plugin named "${duplicatePlugin.name}" already exists. Edit that plugin or choose a unique name.`)
      return
    }

    const rawConfig = form.configJson.trim() || '{}'
    try {
      JSON.parse(rawConfig)
    } catch {
      setError('Config JSON must be valid JSON.')
      return
    }

    // #930 (UX spec 3): a command the organization's allowlist excludes is stopped here rather than at the server, so
    // the message lands next to the field the user must fix instead of as an opaque 400 after a round trip. For an
    // MCP kind the endpoint is stored exactly as sent (`PluginConfigHelper.MergeEndpoint` only rewrites secret kinds),
    // so this value is the one the policy will compare.
    setMcpEndpointValidated(true)
    if (mcpRefusal(policyKind, form.endpointOrCommand)) {
      setError(mcpRefusalError(form.endpointOrCommand))
      document.getElementById('plugin-endpoint')?.focus()
      return
    }

    setIsSaving(true)

    const payload: PluginUpsertRequest = {
      name: trimmedName,
      kind: form.kind.trim() || 'MCP',
      endpointOrCommand: form.endpointOrCommand.trim(),
      isEnabled: form.isEnabled,
      configJson: rawConfig,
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
    const dependents = dependentBots(plugin)
    await confirm({
      title: `Delete the plugin ${plugin.name}?`,
      message: `${plugin.name} is removed, and bots that bind to it lose it from their pipeline.`,
      details:
        dependents.length > 0
          ? [
              `${dependents.length} ${dependents.length === 1 ? 'enabled bot is' : 'enabled bots are'} bound to it: ${
                dependents.map((bot) => `@${bot.name}`).join(', ')
              }.`,
            ]
          : undefined,
      confirmLabel: 'Delete plugin',
      action: async () => {
        setError(null)
        setNotice(null)
        try {
          await deletePlugin(plugin.id)
          // #954: a deleted plugin must not leave its outcome in storage for an id that no longer exists.
          clearStoredOutcome(plugin.id)
          onPluginsChange(pluginsRef.current.filter((p) => p.id !== plugin.id))
          // Issue 731: the dialog named the bots bound when it opened; this is who is
          // actually bound now, so report a gap instead of letting the list the user
          // read quietly disagree with the delete that just happened.
          const stillBound = dependentBotsIn(botsRef.current, plugin).length
          const diff = dependents.length - stillBound
          if (diff !== 0) {
            setNotice(
              diff > 0
                ? `${diff} of the ${dependents.length} ${dependents.length === 1 ? 'bot' : 'bots'} named had already been deleted elsewhere.`
                : `${-diff} more ${-diff === 1 ? 'bot was' : 'bots were'} bound to it after this dialog opened.`,
            )
          }
          if (editingId === plugin.id) {
            closeForm()
          }
        } catch (err) {
          setError(err instanceof Error ? err.message : 'Failed to delete plugin.')
          setNotice(null)
        }
      },
    })
  }

  async function handleTestConnection(plugin: PluginResponse) {
    setError(null)
    setTestingId(plugin.id)
    try {
      const result = await testPlugin(plugin.id)
      writeStoredOutcome(plugin.id, result.ok)
      setTestResults((prev) => ({ ...prev, [plugin.id]: result }))
    } catch (err) {
      writeStoredOutcome(plugin.id, false)
      setTestResults((prev) => ({
        ...prev,
        [plugin.id]: {
          ok: false,
          message: err instanceof Error ? err.message : 'Connection test failed.',
        },
      }))
    } finally {
      setTestingId(null)
    }
  }

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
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

      {!isFormOpen && error && (
        <div
          role="alert"
          className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
        >
          {error}
        </div>
      )}

      {/* Issue 731: the dialog names the bots that lose the plugin; if that set changed
          before the answer, the action says which ones never did. */}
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
          title={editingId ? `Edit ${editingPlugin?.name ?? 'Plugin'}` : 'Register Plugin / MCP'}
          onClose={closeForm}
          dirtyValue={serializeForm(form)}
          formKey={editingId ?? 'new'}
          error={error}
        >
          {(api) => (
            <form onSubmit={handleSubmit} className="space-y-4">
          {isCreating && !selectedType && (
            <div>
              <p className="text-sm font-medium text-slate-700">Choose a plugin type first.</p>
              <div role="radiogroup" aria-label="Plugin type" className="mt-2 grid gap-2 sm:grid-cols-2">
                {PLUGIN_TYPES.map((option) => (
                  <div
                    key={option.kind}
                    className="rounded-lg border border-slate-200 bg-white px-3 py-2 hover:border-indigo-300"
                  >
                    <label className="flex cursor-pointer items-center gap-2 text-sm font-medium text-slate-800">
                      <input
                        type="radio"
                        name="plugin-type"
                        value={option.kind}
                        checked={form.kind === option.kind}
                        onChange={() => handleKindChange(option.kind)}
                      />
                      {option.label}
                    </label>
                    <p className="mt-1 pl-6 text-xs text-slate-500">{option.blurb}</p>
                  </div>
                ))}
              </div>
            </div>
          )}

          {(!isCreating || selectedType) && (
            <>
          <div className="grid gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="plugin-name" className="block text-sm font-medium text-slate-700">
                Plugin Name
              </label>
              <input
                id="plugin-name"
                ref={nameInputRef}
                type="text"
                required
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                placeholder="e.g. github-mcp"
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
            </div>

            <div>
              <span className="block text-sm font-medium text-slate-700">Type</span>
              <p className="mt-1 flex items-center gap-2 text-sm text-slate-600">
                <span className="font-medium">{selectedType?.label ?? form.kind}</span>
                <span className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600">
                  {form.kind}
                </span>
                {isCreating && (
                  <button
                    type="button"
                    onClick={() => handleKindChange('')}
                    className="text-xs font-medium text-indigo-600 hover:text-indigo-700"
                  >
                    Change type
                  </button>
                )}
              </p>
            </div>
          </div>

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

          <div>
            <label htmlFor="plugin-endpoint" className="block text-sm font-medium text-slate-700">
              Endpoint or Command
              {allowlistLocked && (
                <ManagedSettingBadge label="Managed" keyName={MCP_ALLOWLIST_KEY} className="ml-2 align-middle" />
              )}
            </label>
            <input
              id="plugin-endpoint"
              type="text"
              value={form.endpointOrCommand}
              onChange={(e) => {
                setMcpEndpointValidated(false)
                setForm((f) => ({ ...f, endpointOrCommand: e.target.value }))
              }}
              onBlur={() => setMcpEndpointValidated(true)}
              aria-invalid={endpointRefusalShown || undefined}
              aria-describedby={mcpHintHasContent ? mcpEndpointHintId : undefined}
              placeholder="https://mcp.example.com or npx @modelcontextprotocol/server-..."
              className={`mt-1 w-full rounded-lg border px-3 py-2 text-sm text-slate-900 focus:outline-none ${
                endpointRefusalShown
                  ? 'border-red-300 focus:border-red-500'
                  : 'border-slate-300 focus:border-indigo-500'
              }`}
            />
            {/* The reason sits below the field as text, never only in a tooltip (#922 pattern, #930 AC). While the
                user is still typing the allowlist is stated as a neutral hint, and the refusal only once the value is
                settled on blur or submit (#930, UX spec 1-3) - a polite live region would re-announce per keystroke. */}
            <div id={mcpEndpointHintId} className="space-y-0.5">
              {allowlistLocked && (
                <ManagedSettingNote reason={describeLockedSetting(MCP_ALLOWLIST_KEY).reason} />
              )}
              {locksPending && (
                <p className="mt-1 text-xs text-slate-600">Checking which commands your organization allows…</p>
              )}
              {locksFailed && (
                <p className="mt-1 text-xs font-medium text-amber-800">
                  Managed state unavailable.{' '}
                  <button type="button" onClick={retryLocks} className="font-medium text-indigo-600 hover:text-indigo-700">
                    Retry
                  </button>
                </p>
              )}
              {endpointHint && !endpointRefusalShown && (
                <p className="mt-1 text-xs text-slate-600">{endpointHint}</p>
              )}
              {/* Always mounted with its text toggled, because a live region added to the DOM together with its
                  content is not reliably announced; the neutral hint above stays out of it (#930, UX spec 2). */}
              <p aria-live="polite" className={`text-xs font-medium text-red-600 ${endpointRefusalShown ? 'mt-1' : ''}`}>
                {endpointRefusalShown ? endpointRefusalText : ''}
              </p>
            </div>
          </div>

          {form.kind === 'builtin:notifier' && (
            <div className="rounded-lg border border-slate-200 bg-slate-50 px-3 py-2 text-xs text-slate-600">
              Enter the Slack, Microsoft Teams, Discord, or custom incoming webhook URL in{' '}
              <span className="font-semibold">Endpoint or Command</span> above.
            </div>
          )}

          <div>
            <label htmlFor="plugin-config" className="block text-sm font-medium text-slate-700">
              Config JSON
            </label>
            <textarea
              id="plugin-config"
              rows={3}
              value={maskConfigSecrets(form.configJson)}
              onChange={(e) => setForm((f) => ({ ...f, configJson: unmaskConfigSecrets(e.target.value, f.configJson) }))}
              className="mt-1 w-full rounded-lg border border-slate-300 font-mono text-xs text-slate-900 px-3 py-2 focus:border-indigo-500 focus:outline-none"
            />
          </div>
            </>
          )}

          <div className="flex flex-wrap items-center justify-between gap-3 pt-2">
            <div className="flex flex-wrap items-center gap-3">
              <label className="inline-flex items-center gap-2 text-sm text-slate-700">
                <input
                  type="checkbox"
                  checked={form.isEnabled}
                  onChange={(e) => setForm((f) => ({ ...f, isEnabled: e.target.checked }))}
                />
                Enabled
              </label>
              {isCreating && !form.kind && (
                <span id="plugin-type-hint" className="text-xs text-slate-500">
                  Choose a plugin type to continue.
                </span>
              )}
            </div>
            <span className="flex items-center gap-3">
              <button
                type="button"
                onClick={api.requestClose}
                className="text-sm text-slate-500 hover:text-slate-700"
              >
                Cancel
              </button>
              <button
                type="submit"
                disabled={isCreating && !form.kind}
                aria-disabled={isSaving || undefined}
                aria-describedby={isCreating && !form.kind ? 'plugin-type-hint' : undefined}
                className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60 aria-disabled:opacity-60"
              >
                {isSaving ? 'Saving...' : editingId ? 'Save Plugin' : 'Create Plugin'}
              </button>
            </span>
          </div>
        </form>
          )}
        </SettingsFormDialog>
      )}

      <div className="space-y-3">
        {plugins.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
            No plugins or MCP servers configured yet. Click &ldquo;Add Plugin&rdquo; to register an MCP server or built-in provider.
          </div>
        ) : (
          plugins.map((plugin) => (
            <div
              key={plugin.id}
              className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-4 shadow-xs"
            >
              <div className="min-w-0">
                <div className="flex flex-wrap items-center gap-2">
                  <PluginStatusDot plugin={plugin} result={outcomeFor(plugin, testResults)} />
                  <span className="font-semibold text-slate-900">{plugin.name}</span>
                  {duplicateNameIds.has(plugin.id) && (
                    <span
                      title="Rename this plugin or edit the other plugin with the same name."
                      className="rounded-full bg-amber-100 px-2 py-0.5 text-xs font-medium text-amber-800"
                    >
                      Duplicate name
                    </span>
                  )}
                  {plugin.secretUnreadable && <SecretUnreadableBadge label="Unreadable secret: re-enter token" />}
                  {!plugin.secretUnreadable && plugin.secretMissing && (
                    <SecretUnreadableBadge
                      label="Missing secret: enter it again"
                      title="This plugin has no webhook URL or password stored, as after restoring a settings bundle exported without secrets."
                    />
                  )}
                  <span className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600">
                    {plugin.kind}
                  </span>
                  <span className={`rounded-full px-2 py-0.5 text-xs font-medium ${
                    plugin.isEnabled ? 'bg-emerald-50 text-emerald-700' : 'bg-slate-200 text-slate-600'
                  }`}>
                    {plugin.isEnabled ? 'Enabled' : 'Disabled'}
                  </span>
                </div>
                {plugin.endpointOrCommand && (
                  <p className="mt-1 truncate font-mono text-xs text-slate-500">
                    {plugin.endpointOrCommand}
                  </p>
                )}
                {/* #930: a stored value the organization's MCP policy no longer covers. The row stays editable -
                    refusing to save is the server's job - but the mismatch is said here, not only at save time.
                    #942 names which of the two rules it is, because "not in the allowed commands" is the wrong
                    explanation for a saved URL that the egress rule refuses. */}
                {mcpPolicyAppliesTo(plugin.kind) && mcpRefusalKind(plugin.endpointOrCommand, mcpAllowedCommands, mcpEgressRestricted) && (
                  <p className="mt-1 text-xs font-medium text-red-600">
                    {mcpRefusalKind(plugin.endpointOrCommand, mcpAllowedCommands, mcpEgressRestricted) === 'endpoint'
                      ? 'Addresses this machine or a private network, so saving this plugin would be refused.'
                      : 'Not in your organization’s allowed MCP commands, so saving this plugin would be refused.'}
                  </p>
                )}
                {/* #954: dot, sentence and message are one fact read from one lookup, so a reload cannot leave the
                    dot red while the sentence says "Not tested". Only the session knows the message text. */}
                {(() => {
                  const users = dependentBots(plugin)
                  const outcome = outcomeFor(plugin, testResults)
                  const broken = !plugin.isEnabled ? 'is disabled' : outcome?.ok === false ? 'failed its last test' : null
                  return (
                    <>
                      {users.length > 0 && broken ? (
                        <p role="status" className="mt-1 text-xs font-medium text-amber-800">
                          This plugin {broken}, but {users.length} enabled bot{users.length === 1 ? ' uses' : 's use'} it: {users.map((b) => b.name).join(', ')}.
                        </p>
                      ) : null}
                      {/* #961 review: the disclosure must not be suppressed exactly when a remembered failure matters
                          most. With dependents the sentence above already says the plugin failed, so only the
                          provenance is added; without them the failure needs stating as well. */}
                      {outcome?.ok === false && outcome.remembered ? (
                        <p role="status" className="mt-1 text-xs font-medium text-amber-800">
                          {users.length > 0 ? '' : 'This plugin failed its last connection test. '}
                          {REMEMBERED_VERDICT_NOTE}
                        </p>
                      ) : null}
                      {outcome?.message ? (
                        <p className={`mt-1 text-xs font-medium ${outcome.ok ? 'text-emerald-700' : 'text-red-600'}`}>
                          {outcome.message}
                        </p>
                      ) : null}
                    </>
                  )
                })()}
              </div>

              <div className="flex flex-wrap items-center gap-2">
                <button
                  type="button"
                  aria-label={`Test ${plugin.name}`}
                  disabled={testingId === plugin.id}
                  onClick={() => void handleTestConnection(plugin)}
                  className="inline-flex items-center gap-1 rounded-lg border border-slate-200 px-2.5 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-60"
                >
                  <PlugZap className="h-3.5 w-3.5" />
                  {testingId === plugin.id ? 'Testing...' : 'Test'}
                </button>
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
                  className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-600 hover:bg-slate-50 hover:text-slate-900"
                >
                  <Pencil className="h-3.5 w-3.5" />
                  Edit
                </button>
                <button
                  type="button"
                  aria-label={`Delete ${plugin.name}`}
                  onClick={() => void handleDelete(plugin)}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-500 hover:border-red-200 hover:bg-red-50 hover:text-red-600"
                >
                  <Trash2 className="h-3.5 w-3.5" />
                  Delete
                </button>
              </div>
            </div>
          ))
        )}
      </div>
    </div>
  )
}
