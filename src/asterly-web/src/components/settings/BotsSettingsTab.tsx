import { useState, type FormEvent } from 'react'
import {
  Bot,
  Brain,
  Code2,
  Cpu,
  FileText,
  MessageSquare,
  Pencil,
  Plus,
  Power,
  PowerOff,
  Search,
  ShieldAlert,
  Sparkles,
  Terminal,
  Trash2,
  Wrench,
  type LucideIcon,
} from 'lucide-react'
import { createBot, deleteBot, updateBot } from '../../api/client'
import { SettingsFormDialog } from './SettingsFormDialog'
import { serializeForm } from './settingsFormDirty'
import type {
  ApprovalPolicy,
  BotResponse,
  BotUpsertRequest,
  BotSkillPreferences,
  LlmEndpointResponse,
  PluginResponse,
} from '../../types/api'
import { BotAvatar } from '../BotAvatar'
import { useConfirm } from '../ui/ConfirmDialog/useConfirm'
import { useLatestValue } from '../../hooks/useLatestValue'
import { SecretUnreadableBadge } from './SecretUnreadableBadge'
import { findDuplicateName, getDuplicateNameIds } from './settingsValidation'
import useFieldError, { fieldErrorProps, type FieldErrorRule } from './settingsFieldError'
import { FieldErrorText } from './FieldErrorText'
import tokens from '../../tokens.json'
import { BotSkillsEditor } from './BotSkillsEditor'
import { ManagedSettingBadge } from './ManagedSettingBadge'
import {
  APPROVAL_FLOOR_KEY,
  APPROVAL_POLICY_ORDER,
  describeLockedSetting,
  isBelowApprovalFloor,
} from './settingsLocks'
import { useLockedSettings } from '../../hooks/useLockedSettings'
import {
  SearchableList,
  type SearchableListBulkAction,
  type SearchableListItem,
  type SearchableListRowAction,
  type SearchableListStatus,
} from '../ui/SearchableList/SearchableList'

const PRESET_ICONS: { value: string; label: string; Icon?: LucideIcon }[] = [
  { value: 'Bot', label: 'Bot', Icon: Bot },
  { value: 'Brain', label: 'Brain', Icon: Brain },
  { value: 'Code2', label: 'Code', Icon: Code2 },
  { value: 'Cpu', label: 'CPU', Icon: Cpu },
  { value: 'FileText', label: 'Docs', Icon: FileText },
  { value: 'MessageSquare', label: 'Chat', Icon: MessageSquare },
  { value: 'Search', label: 'Search', Icon: Search },
  { value: 'ShieldAlert', label: 'Shield', Icon: ShieldAlert },
  { value: 'Sparkles', label: 'Sparkles', Icon: Sparkles },
  { value: 'Terminal', label: 'Terminal', Icon: Terminal },
  { value: 'Wrench', label: 'Wrench', Icon: Wrench },
  { value: 'initials', label: 'Initials' },
]

const PRESET_COLORS = [
  tokens.avatar.indigo,
  tokens.avatar.sky,
  tokens.avatar.emerald,
  tokens.avatar.amber,
  tokens.avatar.red,
  tokens.avatar.pink,
  tokens.avatar.violet,
  tokens.avatar.slate,
]

const ROLE_TEMPLATES: Array<{
  label: string
  roleDescription: string
  systemPrompt: string
  avatarIcon: string
  avatarColor: string
  approvalPolicy: ApprovalPolicy
  skillProfile: string
}> = [
  {
    label: 'Product Owner (PO)',
    skillProfile: 'planner',
    roleDescription: 'Defines user value, INVEST user stories, Given/When/Then acceptance criteria, and backlog priority.',
    systemPrompt:
      'You are ProductOwner (PO).\n- Translate user goals into INVEST user stories with Given/When/Then acceptance criteria.\n- Separate MVP Must-Haves from Non-Goals.\n- Coordinate with @UxUiDesigner, @Architect, and @QAEngineer.',
    avatarIcon: 'Sparkles',
    avatarColor: tokens.avatar.sky,
    approvalPolicy: 'CriticalOnly',
  },
  {
    label: 'Architect',
    skillProfile: 'planner',
    roleDescription: 'Designs module boundaries, API contracts, data models, resilience, and NFRs.',
    systemPrompt:
      'You are Architect.\n- Define component boundaries, API/event contracts, and persistence schemas.\n- Address latency, concurrency, fault isolation, and KISS/YAGNI tradeoffs.\n- Escalate breaking changes via propose_critical_decision.',
    avatarIcon: 'Cpu',
    avatarColor: tokens.avatar.indigo,
    approvalPolicy: 'CriticalOnly',
  },
  {
    label: 'Developer',
    skillProfile: 'developer',
    roleDescription: 'Writes idiomatic, maintainable code, refactors cleanly, and fixes root-cause bugs.',
    systemPrompt:
      'You are Developer.\n- Propose concrete, idiomatic code following SOLID/DRY.\n- Handle edge cases, cancellation, validation, and resource disposal.\n- Coordinate with @Architect and @Tester.',
    avatarIcon: 'Code2',
    avatarColor: tokens.avatar.emerald,
    approvalPolicy: 'CriticalOnly',
  },
  {
    label: 'UX/UI Designer',
    skillProfile: 'designer',
    roleDescription: 'Crafts intuitive user journeys, visual hierarchy, component states, and WCAG accessibility.',
    systemPrompt:
      'You are UxUiDesigner.\n- Minimize cognitive load and clicks.\n- Specify loading, empty, error, disabled, and confirmation states.\n- Enforce keyboard navigation and WCAG AA contrast.',
    avatarIcon: 'Palette',
    avatarColor: tokens.avatar.pink,
    approvalPolicy: 'None',
  },
  {
    label: 'QA / Tester',
    skillProfile: 'tester',
    roleDescription: 'Builds test strategies, deterministic automated tests, edge-case matrices, and bug repros.',
    systemPrompt:
      'You are QA / Tester.\n- Design test matrices covering happy paths, boundaries, concurrency, and failures.\n- Write deterministic Arrange-Act-Assert tests with exact repro steps.',
    avatarIcon: 'Terminal',
    avatarColor: tokens.avatar.teal,
    approvalPolicy: 'None',
  },
  {
    label: 'Security Engineer',
    skillProfile: 'reviewer',
    roleDescription: 'Audits auth, secret redaction, SSRF/injection risks, and HITL governance.',
    systemPrompt:
      'You are SecurityEngineer.\n- Audit for OWASP Top 10 risks, secret exposure, and SSRF/injection.\n- Require propose_critical_decision for external mutations or sensitive actions.',
    avatarIcon: 'Shield',
    avatarColor: tokens.avatar.red,
    approvalPolicy: 'CriticalOnly',
  },
]

function parseStringArrayJson(raw: string): string[] {
  try {
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? parsed.filter((x): x is string => typeof x === 'string') : []
  } catch {
    return []
  }
}

interface BotFormState extends BotSkillPreferences {
  name: string
  roleDescription: string
  systemPrompt: string
  isEnabled: boolean
  avatarIcon: string
  avatarColor: string
  llmEndpointId: string
  modelIdOverride: string
  baseUrlOverride: string
  apiKeyOverride: string
  clearApiKeyOverride: boolean
  approvalPolicy: ApprovalPolicy
  selectedPluginIds: string[]
  selectedMcpIds: string[]
}

function emptyFormState(defaultEndpointId = ''): BotFormState {
  return {
    name: '',
    roleDescription: '',
    systemPrompt: '',
    isEnabled: true,
    avatarIcon: 'Bot',
    avatarColor: tokens.avatar.indigo,
    llmEndpointId: defaultEndpointId,
    modelIdOverride: '',
    baseUrlOverride: '',
    apiKeyOverride: '',
    clearApiKeyOverride: false,
    approvalPolicy: 'CriticalOnly',
    selectedPluginIds: [],
    selectedMcpIds: [],
    skillProfile: 'auto',
    defaultSkillsEnabled: true,
    skillOverridesJson: '{}',
  }
}

function botToFormState(bot: BotResponse): BotFormState {
  return {
    name: bot.name,
    roleDescription: bot.roleDescription,
    systemPrompt: bot.systemPrompt,
    isEnabled: bot.isEnabled,
    avatarIcon: bot.avatarIcon || 'Bot',
    avatarColor: bot.avatarColor || tokens.avatar.indigo,
    llmEndpointId: bot.llmEndpointId ?? '',
    modelIdOverride: bot.modelIdOverride ?? '',
    baseUrlOverride: bot.baseUrlOverride ?? '',
    apiKeyOverride: '',
    clearApiKeyOverride: false,
    approvalPolicy: bot.approvalPolicy,
    selectedPluginIds: parseStringArrayJson(bot.pluginBindingsJson),
    selectedMcpIds: parseStringArrayJson(bot.mcpServerIdsJson),
    skillProfile: bot.skillProfile ?? 'auto',
    defaultSkillsEnabled: bot.defaultSkillsEnabled ?? true,
    skillOverridesJson: bot.skillOverridesJson ?? '{}',
  }
}

/** Plugin chips shown per bot row before the rest collapse into "+N more". */
const MAX_PLUGIN_CHIPS = 3

export interface BotsSettingsTabProps {
  bots: BotResponse[]
  endpoints: LlmEndpointResponse[]
  plugins: PluginResponse[]
  onBotsChange: (bots: BotResponse[]) => void
}

interface BotListItem extends SearchableListItem {
  id: string
  name: string
  label: string
  description: string
  status: SearchableListStatus
  searchText: string
  bot: BotResponse
  endpoint: LlmEndpointResponse | undefined
  boundPlugins: PluginResponse[]
}

function buildBotTogglePayload(bot: BotResponse, isEnabled: boolean): BotUpsertRequest {
  return {
    name: bot.name,
    roleDescription: bot.roleDescription,
    systemPrompt: bot.systemPrompt,
    isEnabled,
    avatarIcon: bot.avatarIcon,
    avatarColor: bot.avatarColor,
    llmEndpointId: bot.llmEndpointId,
    baseUrlOverride: bot.baseUrlOverride,
    apiKeyOverride: null,
    modelIdOverride: bot.modelIdOverride,
    approvalPolicy: bot.approvalPolicy,
    pluginBindingsJson: bot.pluginBindingsJson,
    mcpServerIdsJson: bot.mcpServerIdsJson,
    skillProfile: bot.skillProfile,
    defaultSkillsEnabled: bot.defaultSkillsEnabled,
    skillOverridesJson: bot.skillOverridesJson,
  }
}

/**
 * Which input a rejected bot save belongs to. Matches both the local duplicate
 * check and the server wording, so the message lands where it was triggered.
 */
const BOT_FIELD_ERROR_RULES: FieldErrorRule[] = [
  { fieldId: 'bot-name', pattern: /already exists|Bot name must be/i },
  { fieldId: 'bot-baseurl-override', pattern: /BaseUrlOverride/i },
]

/** Option text for the approval select. Kept next to the floor logic so a locked install cannot show a stale label. */
const approvalOptionLabels: Record<ApprovalPolicy, string> = {
  None: 'None (auto-execute)',
  CriticalOnly: 'CriticalOnly (ask for critical actions)',
  Always: 'Always (require human approval)',
}

export function BotsSettingsTab({
  bots,
  endpoints,
  plugins,
  onBotsChange,
}: BotsSettingsTabProps) {
  const confirm = useConfirm()
  // #830: which approval choices the organization ruled out, and whether it pinned the floor at all. Both come
  // from the same read, and a read that has not answered or that failed must leave the select fully usable -
  // claiming a lock the backend never reported would hide a choice the save endpoint would have accepted.
  const { approvalFloor, isLocked, pending: locksPending, failed: locksFailed, retry: retryLocks } = useLockedSettings()
  const approvalIsLocked = isLocked(APPROVAL_FLOOR_KEY)
  // Issue 717: the confirm `action` runs whenever the user answers, possibly after a
  // refresh replaced `bots`; the write-back must resolve against the latest list.
  const botsRef = useLatestValue(bots)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [isFormOpen, setIsFormOpen] = useState(false)
  const [form, setForm] = useState<BotFormState>(() => emptyFormState())
  const [isSaving, setIsSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [notice, setNotice] = useState<string | null>(null)
  const [bulkLoadingIds, setBulkLoadingIds] = useState<string[]>([])

  const editingBot = editingId ? bots.find((b) => b.id === editingId) ?? null : null
  const fieldError = useFieldError(error, BOT_FIELD_ERROR_RULES)
  const duplicateNameIds = getDuplicateNameIds(bots)
  const mcpPlugins = plugins.filter((p) => p.kind.toLowerCase() === 'mcp')
  const toolPlugins = plugins.filter((p) => p.kind.toLowerCase() !== 'mcp')
  const botIdSet = new Set(bots.map((b) => b.id))
  const activeSelectedIds = selectedIds.filter((id) => botIdSet.has(id))

  const botItems: BotListItem[] = bots.map((bot) => {
    const endpoint = endpoints.find((e) => e.id === bot.llmEndpointId)
    const boundIds = new Set([
      ...parseStringArrayJson(bot.pluginBindingsJson),
      ...parseStringArrayJson(bot.mcpServerIdsJson),
    ])
    const boundPlugins = plugins.filter((p) => boundIds.has(p.id) || boundIds.has(p.name))
    const searchText = [
      bot.name,
      bot.roleDescription,
      endpoint?.name ?? '',
      ...boundPlugins.map((p) => p.name),
    ]
      .filter(Boolean)
      .join(' ')

    return {
      id: bot.id,
      name: bot.name,
      label: bot.name,
      description: bot.roleDescription,
      status: bot.isEnabled ? 'active' : 'inactive',
      searchText,
      bot,
      endpoint,
      boundPlugins,
    }
  })

  function openCreateForm() {
    const defaultEndpoint = endpoints.find((e) => e.isDefault)?.id ?? ''
    setEditingId(null)
    setForm(emptyFormState(defaultEndpoint))
    setError(null)
    setIsFormOpen(true)
  }

  function openEditForm(bot: BotResponse) {
    setEditingId(bot.id)
    setForm(botToFormState(bot))
    setError(null)
    setIsFormOpen(true)
  }

  function closeForm() {
    setIsFormOpen(false)
    setEditingId(null)
    setError(null)
  }

  function toggleBinding(id: string, kind: 'mcp' | 'plugin') {
    setForm((prev) => {
      const key = kind === 'mcp' ? 'selectedMcpIds' : 'selectedPluginIds'
      const current = prev[key]
      const next = current.includes(id)
        ? current.filter((item) => item !== id)
        : [...current, id]
      return { ...prev, [key]: next }
    })
  }

  async function handleSubmit(e: FormEvent) {
    e.preventDefault()
    // aria-disabled keeps focus on the button while saving, so a second activation is ignored here (issue 409).
    if (isSaving) return
    setError(null)

    const trimmedName = form.name.trim()
    const duplicateBot = findDuplicateName(bots, trimmedName, editingId)
    if (duplicateBot) {
      setError(`A bot named "${duplicateBot.name}" already exists. Edit that bot or choose a unique name.`)
      return
    }

    setIsSaving(true)
    const payload: BotUpsertRequest = {
      name: trimmedName,
      roleDescription: form.roleDescription.trim(),
      systemPrompt: form.systemPrompt,
      isEnabled: form.isEnabled,
      avatarIcon: form.avatarIcon,
      avatarColor: form.avatarColor,
      llmEndpointId: form.llmEndpointId ? form.llmEndpointId : null,
      baseUrlOverride: form.baseUrlOverride.trim() || null,
      modelIdOverride: form.modelIdOverride.trim() || null,
      apiKeyOverride: form.clearApiKeyOverride
        ? ''
        : form.apiKeyOverride.trim()
          ? form.apiKeyOverride.trim()
          : null,
      approvalPolicy: form.approvalPolicy,
      pluginBindingsJson: JSON.stringify(form.selectedPluginIds),
      mcpServerIdsJson: JSON.stringify(form.selectedMcpIds),
      skillProfile: form.skillProfile,
      defaultSkillsEnabled: form.defaultSkillsEnabled,
      skillOverridesJson: form.skillOverridesJson,
    }

    try {
      if (editingId) {
        const updated = await updateBot(editingId, payload)
        onBotsChange(bots.map((b) => (b.id === editingId ? updated : b)))
      } else {
        const created = await createBot(payload)
        onBotsChange([...bots, created])
      }
      closeForm()
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save bot.')
    } finally {
      setIsSaving(false)
    }
  }

  async function handleToggleEnabled(bot: BotResponse) {
    setError(null)
    try {
      const updated = await updateBot(bot.id, buildBotTogglePayload(bot, !bot.isEnabled))
      onBotsChange(bots.map((b) => (b.id === bot.id ? updated : b)))
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to toggle bot status.')
    }
  }

  async function handleDelete(bot: BotResponse) {
    setError(null)
    await confirm({
      title: `Delete the bot @${bot.name}?`,
      message: `@${bot.name} is removed, and any direct chat room with it is deleted too.`,
      confirmLabel: 'Delete bot',
      action: async () => {
        try {
          await deleteBot(bot.id)
          onBotsChange(botsRef.current.filter((b) => b.id !== bot.id))
          setSelectedIds((prev) => prev.filter((id) => id !== bot.id))
          if (editingId === bot.id) {
            closeForm()
          }
        } catch (err) {
          setError(err instanceof Error ? err.message : 'Failed to delete bot.')
        }
      },
    })
  }

  async function handleBulkSetEnabled(ids: string[], isEnabled: boolean) {
    const targetBots = bots.filter((b) => ids.includes(b.id))
    if (targetBots.length === 0) {
      return
    }
    setError(null)
    setBulkLoadingIds(ids)
    try {
      const results = await Promise.allSettled(
        targetBots.map((bot) => updateBot(bot.id, buildBotTogglePayload(bot, isEnabled))),
      )
      const updatedById = new Map<string, BotResponse>()
      let firstError: string | null = null
      for (const result of results) {
        if (result.status === 'fulfilled') {
          updatedById.set(result.value.id, result.value)
        } else if (!firstError) {
          firstError =
            result.reason instanceof Error
              ? result.reason.message
              : `Failed to ${isEnabled ? 'enable' : 'disable'} selected bots.`
        }
      }
      if (updatedById.size > 0) {
        onBotsChange(bots.map((b) => updatedById.get(b.id) ?? b))
      }
      if (firstError) {
        setError(firstError)
      } else {
        setSelectedIds([])
      }
    } finally {
      setBulkLoadingIds([])
    }
  }

  async function handleBulkEnable(ids: string[]) {
    await handleBulkSetEnabled(ids, true)
  }

  async function handleBulkDisable(ids: string[]) {
    await handleBulkSetEnabled(ids, false)
  }

  async function handleBulkDelete(ids: string[]) {
    const targetBots = bots.filter((b) => ids.includes(b.id))
    if (targetBots.length === 0) {
      return
    }
    const promised = targetBots.length
    const isSingle = targetBots.length === 1
    await confirm({
      title: isSingle ? `Delete the bot @${targetBots[0].name}?` : `Delete ${targetBots.length} selected bots?`,
      message: isSingle
        ? `@${targetBots[0].name} is removed, and any direct chat room with it is deleted too.`
        : `${targetBots.length} bots are removed, and any direct chat room with them is deleted too.`,
      details: isSingle ? undefined : targetBots.map((bot) => `@${bot.name}`),
      confirmLabel: isSingle ? 'Delete bot' : 'Delete bots',
      // Issue 731: recomputed at answer time from the live list, so a bot deleted in
      // another window is not DELETEd again (a 404 that would hide the real outcome).
      // The copy above can then promise more rows than disappear, which the action
      // reports instead of swallowing.
      action: async () => {
        const current = botsRef.current.filter((b) => ids.includes(b.id))
        const gone = promised - current.length
        if (gone > 0) {
          setNotice(
            current.length === 0
              ? promised === 1
                ? 'This bot was already deleted elsewhere, so nothing was deleted.'
                : `All ${promised} were already deleted elsewhere, so nothing was deleted.`
              : `${gone} of ${promised} ${gone === 1 ? 'was' : 'were'} already deleted elsewhere; deleting the remaining ${current.length}.`,
          )
        } else {
          setNotice(null)
        }
        await deleteSelectedBots(ids, current)
      },
    })
  }

  // Body kept as-is from the window.confirm version, so a failed delete still surfaces
  // through setError rather than through the dialog.
  async function deleteSelectedBots(ids: string[], targetBots: BotResponse[]) {
    setError(null)
    setBulkLoadingIds(ids)
    try {
      const results = await Promise.allSettled(
        targetBots.map(async (bot) => {
          await deleteBot(bot.id)
          return bot.id
        }),
      )
      const deletedIds = new Set<string>()
      let firstError: string | null = null
      for (const result of results) {
        if (result.status === 'fulfilled') {
          deletedIds.add(result.value)
        } else if (!firstError) {
          firstError =
            result.reason instanceof Error ? result.reason.message : 'Failed to delete selected bots.'
        }
      }
      if (deletedIds.size > 0) {
        onBotsChange(botsRef.current.filter((b) => !deletedIds.has(b.id)))
        setSelectedIds((prev) => prev.filter((id) => !deletedIds.has(id)))
        if (editingId && deletedIds.has(editingId)) {
          closeForm()
        }
      }
      if (firstError) {
        setError(firstError)
      }
    } finally {
      setBulkLoadingIds([])
    }
  }

  const bulkActions: SearchableListBulkAction<BotListItem>[] = [
    {
      id: 'enable',
      label: 'Enable Selected',
      icon: <Power className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'primary',
      onAction: (_selectedItems, ids) => handleBulkEnable(ids),
    },
    {
      id: 'disable',
      label: 'Disable Selected',
      icon: <PowerOff className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'default',
      onAction: (_selectedItems, ids) => handleBulkDisable(ids),
    },
    {
      id: 'delete',
      label: 'Delete Selected',
      icon: <Trash2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'danger',
      onAction: (_selectedItems, ids) => handleBulkDelete(ids),
    },
  ]

  const rowActions: SearchableListRowAction<BotListItem>[] = [
    {
      id: 'edit',
      label: 'Edit',
      icon: <Pencil className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'default',
      onAction: (item) => openEditForm(item.bot),
    },
    {
      id: 'toggle',
      label: 'Toggle',
      icon: <Power className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'default',
      onAction: (item) => handleToggleEnabled(item.bot),
    },
    {
      id: 'delete',
      label: 'Delete',
      icon: <Trash2 className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />,
      variant: 'danger',
      onAction: (item) => handleDelete(item.bot),
    },
  ]

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-semibold text-slate-900">Bots</h2>
          <p className="text-sm text-slate-500">
            Configure AI participants, avatars, approval policies, and model/plugin bindings.
          </p>
        </div>
        <button
          type="button"
          onClick={openCreateForm}
          className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-sm font-medium text-white shadow-xs hover:bg-indigo-700"
        >
          <Plus className="h-4 w-4" />
          New Bot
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

      {/* Issue 731: a bulk delete that skipped rows removed elsewhere must say so here,
          in a polite status region separate from the error above. */}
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
          title={editingId ? `Edit ${editingBot?.name ?? 'Bot'}` : 'Create New Bot'}
          onClose={closeForm}
          dirtyValue={serializeForm(form)}
          formKey={editingId ?? 'new'}
          error={error}
          size="xl"
        >
          <form onSubmit={handleSubmit} className="space-y-5">
          <div className="flex items-center gap-3 border-b border-slate-100 pb-3">
            <BotAvatar
              name={form.name || 'Bot'}
              avatarIcon={form.avatarIcon}
              avatarColor={form.avatarColor}
              size="lg"
            />
            <p className="text-xs text-slate-500">
              Live avatar preview updates as you customize icon and color.
            </p>
          </div>

          <section aria-labelledby="bot-section-identity" className="space-y-4">
            <h4 id="bot-section-identity" className="border-b border-slate-100 pb-1 text-sm font-semibold text-slate-900">Identity</h4>
            <div>
              <label htmlFor="bot-name" className="block text-sm font-medium text-slate-700">
                Bot Name
              </label>
              <input
                id="bot-name"
                type="text"
                required
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                placeholder="e.g. Architect"
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                {...fieldErrorProps('bot-name', fieldError)}
              />
              <FieldErrorText fieldId="bot-name" error={fieldError} />
              <p className="mt-1 text-xs text-slate-400">2-32 letters, digits, underscores, or hyphens.</p>
            </div>

          <div>
            <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
              <span className="text-xs font-medium text-slate-500">Quick-apply specialist template:</span>
              <div className="flex flex-wrap gap-1.5">
                {ROLE_TEMPLATES.map((tpl) => (
                  <button
                    key={tpl.label}
                    type="button"
                    onClick={() =>
                      setForm((f) => ({
                        ...f,
                        roleDescription: tpl.roleDescription,
                        systemPrompt: tpl.systemPrompt,
                        avatarIcon: tpl.avatarIcon,
                        avatarColor: tpl.avatarColor,
                        approvalPolicy: tpl.approvalPolicy,
                        skillProfile: tpl.skillProfile,
                      }))
                    }
                    className="rounded-md border border-slate-200 bg-slate-50 px-2 py-0.5 text-xs font-medium text-slate-700 hover:border-indigo-300 hover:bg-indigo-50 hover:text-indigo-700"
                  >
                    {tpl.label}
                  </button>
                ))}
              </div>
            </div>
            <label htmlFor="bot-role" className="block text-sm font-medium text-slate-700">
              Role Description
            </label>
            <input
              id="bot-role"
              type="text"
              value={form.roleDescription}
              onChange={(e) => setForm((f) => ({ ...f, roleDescription: e.target.value }))}
              placeholder="Short summary of what this bot specializes in"
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
          </div>

          {/* Avatar & Color Picker */}
          <div className="grid gap-4 rounded-lg border border-slate-100 bg-slate-50 p-4 sm:grid-cols-2">
            <div>
              <span className="block text-xs font-semibold uppercase tracking-wider text-slate-500">
                Avatar Icon
              </span>
              <div className="mt-2 flex flex-wrap gap-1.5">
                {PRESET_ICONS.map(({ value, label, Icon }) => {
                  const selected = form.avatarIcon.toLowerCase() === value.toLowerCase()
                  return (
                    <button
                      key={value}
                      type="button"
                      onClick={() => setForm((f) => ({ ...f, avatarIcon: value }))}
                      title={label}
                      aria-label={`Icon ${label}`}
                      aria-pressed={selected}
                      className={`inline-flex h-8 items-center justify-center rounded-md border px-2 text-xs font-medium transition ${
                        selected
                          ? 'border-indigo-600 bg-indigo-50 text-indigo-700'
                          : 'border-slate-200 bg-white text-slate-600 hover:bg-slate-100'
                      }`}
                    >
                      {Icon ? <Icon className="h-4 w-4" /> : <span>AB</span>}
                    </button>
                  )
                })}
              </div>
            </div>

            <div>
              <span className="block text-xs font-semibold uppercase tracking-wider text-slate-500">
                Avatar Color
              </span>
              <div className="mt-2 flex flex-wrap items-center gap-2">
                {PRESET_COLORS.map((hex) => {
                  const selected = form.avatarColor.toLowerCase() === hex.toLowerCase()
                  return (
                    <button
                      key={hex}
                      type="button"
                      onClick={() => setForm((f) => ({ ...f, avatarColor: hex }))}
                      aria-label={`Color ${hex}`}
                      aria-pressed={selected}
                      className={`h-7 w-7 rounded-full border-2 transition ${
                        selected ? 'scale-110 border-slate-900' : 'border-transparent'
                      }`}
                      style={{ backgroundColor: hex }}
                    />
                  )
                })}
                <label className="inline-flex items-center gap-1.5 text-xs text-slate-600">
                  <span>Custom</span>
                  <input
                    type="color"
                    aria-label="Custom avatar color"
                    value={form.avatarColor}
                    onChange={(e) => setForm((f) => ({ ...f, avatarColor: e.target.value }))}
                    className="h-7 w-8 cursor-pointer rounded border border-slate-300 bg-white p-0.5"
                  />
                </label>
              </div>
            </div>
          </div>

          </section>

          <section aria-labelledby="bot-section-instructions" className="space-y-4">
            <h4 id="bot-section-instructions" className="border-b border-slate-100 pb-1 text-sm font-semibold text-slate-900">Instructions</h4>
          <div>
            <BotSkillsEditor botName={form.name} value={form}
              onChange={(preferences) => setForm((f) => ({ ...f, ...preferences }))} />
          </div>

          <div>
            <label htmlFor="bot-prompt" className="block text-sm font-medium text-slate-700">
              System Prompt
            </label>
            <textarea
              id="bot-prompt"
              rows={6}
              value={form.systemPrompt}
              onChange={(e) => setForm((f) => ({ ...f, systemPrompt: e.target.value }))}
              placeholder="Instructions and persona for this bot..."
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm leading-relaxed text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
          </div>

          </section>

          <section aria-labelledby="bot-section-model" className="space-y-4">
            <h4 id="bot-section-model" className="border-b border-slate-100 pb-1 text-sm font-semibold text-slate-900">Model</h4>
          {/* LLM Endpoint & Optional Per-Bot Overrides */}
          <div className="space-y-3 rounded-lg border border-slate-100 bg-slate-50 p-4">
            <div className="grid gap-3 sm:grid-cols-2">
              <div>
                <label htmlFor="bot-endpoint" className="block text-xs font-medium text-slate-700">
                  LLM Endpoint
                </label>
                <select
                  id="bot-endpoint"
                  value={form.llmEndpointId}
                  onChange={(e) => setForm((f) => ({ ...f, llmEndpointId: e.target.value }))}
                  className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                >
                  <option value="">Use default endpoint</option>
                  {endpoints.map((ep) => (
                    <option key={ep.id} value={ep.id}>
                      {ep.name} ({ep.provider} · {ep.modelId}){ep.isDefault ? ' [Default]' : ''}
                    </option>
                  ))}
                </select>
              </div>

              <div>
                <label htmlFor="bot-model-override" className="block text-xs font-medium text-slate-700">
                  Model ID Override (optional)
                </label>
                <input
                  id="bot-model-override"
                  type="text"
                  value={form.modelIdOverride}
                  onChange={(e) => setForm((f) => ({ ...f, modelIdOverride: e.target.value }))}
                  placeholder="e.g. gpt-4o"
                  className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                />
              </div>

              <div>
                <label htmlFor="bot-baseurl-override" className="block text-xs font-medium text-slate-700">
                  Base URL Override (optional)
                </label>
                <input
                  id="bot-baseurl-override"
                  type="url"
                  value={form.baseUrlOverride}
                  onChange={(e) => setForm((f) => ({ ...f, baseUrlOverride: e.target.value }))}
                  placeholder="https://custom.endpoint/v1"
                  className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                  {...fieldErrorProps('bot-baseurl-override', fieldError)}
                />
                <FieldErrorText fieldId="bot-baseurl-override" error={fieldError} />
              </div>

              <div>
                <label htmlFor="bot-apikey-override" className="block text-xs font-medium text-slate-700">
                  API Key Override (optional)
                </label>
                <input
                  id="bot-apikey-override"
                  type="password"
                  value={form.apiKeyOverride}
                  disabled={form.clearApiKeyOverride}
                  onChange={(e) => setForm((f) => ({ ...f, apiKeyOverride: e.target.value }))}
                  placeholder={
                    editingBot?.secretUnreadable
                      ? 'Stored key cannot be decrypted: re-enter API key'
                      : editingBot?.hasApiKeyOverride
                      ? 'Leave blank to keep existing override'
                      : 'sk-...'
                  }
                  className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none disabled:bg-slate-100"
                />
                {editingBot?.hasApiKeyOverride && (
                  <label className="mt-1 inline-flex items-center gap-1.5 text-xs text-slate-600">
                    <input
                      type="checkbox"
                      checked={form.clearApiKeyOverride}
                      onChange={(e) =>
                        setForm((f) => ({
                          ...f,
                          clearApiKeyOverride: e.target.checked,
                          apiKeyOverride: '',
                        }))
                      }
                    />
                    Clear existing API key override
                  </label>
                )}
              </div>
            </div>
          </div>

          </section>

          <section aria-labelledby="bot-section-tools" className="space-y-4">
            <h4 id="bot-section-tools" className="border-b border-slate-100 pb-1 text-sm font-semibold text-slate-900">Tools</h4>
            {plugins.length === 0 && (
              <p className="text-sm text-slate-500">No plugins or MCP servers are registered yet. Add them in Plugins &amp; MCP.</p>
            )}
          {/* Plugins & MCP Bindings */}
          {plugins.length > 0 && (
            <div className="space-y-2 rounded-lg border border-slate-100 bg-slate-50 p-4">
              <div className="grid gap-2 sm:grid-cols-2">
                {mcpPlugins.map((p) => (
                  <label
                    key={p.id}
                    className="flex items-center gap-2 rounded-md border border-slate-200 bg-white px-3 py-2 text-sm text-slate-700"
                  >
                    <input
                      type="checkbox"
                      aria-label={`Assign MCP server ${p.name}`}
                      checked={form.selectedMcpIds.includes(p.id)}
                      onChange={() => toggleBinding(p.id, 'mcp')}
                    />
                    <span className="font-medium">{p.name}</span>
                    <span className="ml-auto flex items-center gap-1">
                      {!p.isEnabled && (
                        <span className="rounded bg-amber-100 px-1.5 py-0.5 text-micro font-medium text-amber-800">
                          Global Off
                        </span>
                      )}
                      <span className="rounded bg-slate-100 px-1.5 py-0.5 text-micro font-medium text-slate-600">
                        {p.kind}
                      </span>
                    </span>
                  </label>
                ))}
                {toolPlugins.map((p) => (
                  <label
                    key={p.id}
                    className="flex items-center gap-2 rounded-md border border-slate-200 bg-white px-3 py-2 text-sm text-slate-700"
                  >
                    <input
                      type="checkbox"
                      aria-label={`Assign plugin ${p.name}`}
                      checked={form.selectedPluginIds.includes(p.id)}
                      onChange={() => toggleBinding(p.id, 'plugin')}
                    />
                    <span className="font-medium">{p.name}</span>
                    <span className="ml-auto flex items-center gap-1">
                      {!p.isEnabled && (
                        <span className="rounded bg-amber-100 px-1.5 py-0.5 text-micro font-medium text-amber-800">
                          Global Off
                        </span>
                      )}
                      <span className="rounded bg-slate-100 px-1.5 py-0.5 text-micro font-medium text-slate-600">
                        {p.kind}
                      </span>
                    </span>
                  </label>
                ))}
              </div>
            </div>
          )}

          </section>

          <section aria-labelledby="bot-section-approvals" className="space-y-4">
            <h4 id="bot-section-approvals" className="border-b border-slate-100 pb-1 text-sm font-semibold text-slate-900">Approvals</h4>
            <div>
              <label htmlFor="bot-approval" className="block text-sm font-medium text-slate-700">
                Approval Policy
                {approvalIsLocked && <ManagedSettingBadge className="ml-2 align-middle" />}
              </label>
              <p id="bot-approval-description" className="mt-0.5 text-xs text-slate-500">
                {approvalIsLocked
                  ? describeLockedSetting(APPROVAL_FLOOR_KEY).reason
                  : 'Controls when this bot must ask a human before replying or calling a tool.'}
              </p>
              <select
                id="bot-approval"
                value={form.approvalPolicy}
                onChange={(e) =>
                  setForm((f) => ({ ...f, approvalPolicy: e.target.value as ApprovalPolicy }))
                }
                aria-describedby="bot-approval-description"
                className="mt-1 w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              >
                {APPROVAL_POLICY_ORDER.map((policy) => (
                  <option
                    key={policy}
                    value={policy}
                    disabled={isBelowApprovalFloor(policy, approvalFloor)}
                  >
                    {approvalOptionLabels[policy]}
                    {isBelowApprovalFloor(policy, approvalFloor)
                      ? ` - not allowed by your organization (minimum ${approvalFloor})`
                      : ''}
                  </option>
                ))}
              </select>
              {locksPending && (
                <p role="status" className="mt-1 text-xs text-slate-500">
                  Checking whether your organization manages this setting…
                </p>
              )}
              {locksFailed && (
                <p className="mt-1 text-xs text-amber-700">
                  Couldn't read whether this setting is managed.{' '}
                  <button type="button" onClick={retryLocks} className="font-medium underline">Retry</button>
                </p>
              )}
            </div>

          </section>


          <div className="flex flex-wrap items-center justify-between gap-3 pt-2">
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
              aria-disabled={isSaving || undefined}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60 aria-disabled:opacity-60"
            >
              {isSaving ? 'Saving...' : editingId ? 'Save Bot' : 'Create Bot'}
            </button>
          </div>
        </form>
        </SettingsFormDialog>
      )}

      {/* Bot List */}
      <SearchableList<BotListItem>
        items={botItems}
        selectedIds={activeSelectedIds}
        onSelectionChange={setSelectedIds}
        loadingIds={bulkLoadingIds}
        bulkActions={bulkActions}
        rowActions={rowActions}
        showSelectAll={bots.length > 0}
        searchLabel="Search bots"
        searchPlaceholder="Search bots..."
        ariaLabel="Bots list"
        emptyMessage={
          bots.length === 0
            ? 'No bots configured yet. Click "New Bot" to create one.'
            : 'No bots match your search.'
        }
        renderRow={(item) => {
          const { bot, endpoint, boundPlugins } = item
          return (
            <div className="flex min-w-0 items-center gap-3">
              <BotAvatar
                name={bot.name}
                avatarIcon={bot.avatarIcon}
                avatarColor={bot.avatarColor}
                size="md"
              />
              <div className="min-w-0">
                <div className="flex flex-wrap items-center gap-2">
                  <span className="font-semibold text-slate-900">{bot.name}</span>
                  {duplicateNameIds.has(bot.id) && (
                    <span
                      title="Rename this bot or edit the other bot with the same name."
                      className="rounded-full bg-amber-100 px-2 py-0.5 text-xs font-medium text-amber-800"
                    >
                      Duplicate name
                    </span>
                  )}
                  {bot.secretUnreadable && (
                    <SecretUnreadableBadge label="Unreadable key: re-enter API key" />
                  )}
                  {bot.approvalPolicy !== 'CriticalOnly' && (
                    <span
                      title={bot.approvalPolicy === 'None' ? 'Tools run without asking for approval.' : 'Every tool call asks for approval.'}
                      className={`rounded-full px-2 py-0.5 text-xs font-medium ${
                        bot.approvalPolicy === 'None' ? 'bg-amber-100 text-amber-800' : 'bg-slate-100 text-slate-700'
                      }`}
                    >
                      {bot.approvalPolicy === 'None' ? 'No approval' : 'Approval: always'}
                    </span>
                  )}
                  {endpoint && (
                    <span className="rounded-full bg-indigo-50 px-2 py-0.5 text-xs font-medium text-indigo-700">
                      {endpoint.name}
                    </span>
                  )}
                  {bot.modelIdOverride && (
                    <span className="rounded-full bg-amber-50 px-2 py-0.5 text-xs font-medium text-amber-700">
                      {bot.modelIdOverride}
                    </span>
                  )}
                  {boundPlugins.slice(0, MAX_PLUGIN_CHIPS).map((p) => (
                    <span
                      key={p.id}
                      className={`rounded-full px-2 py-0.5 text-xs font-medium ${
                        p.isEnabled
                          ? 'bg-emerald-50 text-emerald-700'
                          : 'bg-slate-100 text-slate-500 line-through'
                      }`}
                    >
                      {p.name}
                    </span>
                  ))}
                  {boundPlugins.length > MAX_PLUGIN_CHIPS && (
                    <span
                      title={boundPlugins.slice(MAX_PLUGIN_CHIPS).map((p) => p.name).join(', ')}
                      className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600"
                    >
                      +{boundPlugins.length - MAX_PLUGIN_CHIPS} more
                    </span>
                  )}
                </div>
                {bot.roleDescription && (
                  <p className="mt-0.5 truncate text-sm text-slate-500">{bot.roleDescription}</p>
                )}
              </div>
            </div>
          )
        }}
      />
    </div>
  )
}
