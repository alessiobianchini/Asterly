import { useEffect, useState, type FormEvent } from 'react'
import { Archive, Folder, FolderOpen, Hash, Pencil, Plug, Plus, Trash2 } from 'lucide-react'
import {
  ApiError,
  archiveRoom,
  browseFolders,
  createRoom,
  deleteRoom,
  getRoomAutomation,
  getRoomIndexStatus,
  refreshRoomIndex,
  updateRoom,
  updateRoomAutomation,
  updateRoomBots,
} from '../../api/client'
import type {
  BotResponse,
  FolderBrowseResponse,
  PluginResponse,
  RoomAutomationRequest,
  RoomAutomationResponse,
  RoomAutomationState,
  RoomIndexStatus,
  RoomResponse,
} from '../../types/api'
import { BotAvatar } from '../BotAvatar'
import { useBackupErasureOption } from '../../hooks/useBackupErasureOption'
import { SlideOver } from '../ui/SlideOver/SlideOver'
import { SettingsFormDialog } from './SettingsFormDialog'
import { serializeForm } from './settingsFormDirty'
import { findDuplicateName, getDuplicateNameIds } from './settingsValidation'
import { useConfirm } from '../ui/ConfirmDialog/useConfirm'
import { useLatestValue } from '../../hooks/useLatestValue'

function parsePluginBindings(raw?: string): string[] {
  if (!raw) return []
  try {
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? parsed.map(String) : []
  } catch {
    return []
  }
}

/** Same bounds the API validates (RoomAutomationOverride.Min/MaxIntervalMinutes); blank or NaN falls back to 1. */
function clampInterval(raw: string): number {
  const parsed = Number(raw)
  if (!Number.isFinite(parsed)) return 1
  return Math.min(1440, Math.max(1, Math.floor(parsed)))
}

/**
 * A job that is off reports interval 0, so switching it on would otherwise show an empty field and post "on at 0".
 * Seeding the default keeps what the form displays equal to what the server resolves.
 */
function intervalFor(enabled: boolean, minutes: number, fallback: number): number {
  if (!enabled) return minutes
  return minutes > 0 ? minutes : fallback
}

/**
 * What a room that has never been configured looks like: both jobs off and no interval chosen. Used as the starting
 * point of the create form, where there is no stored state to read, so the switches show the same defaults the
 * server would resolve rather than an empty field.
 */
function unsetAutomation(): RoomAutomationState {
  return { heartbeatEnabled: false, heartbeatMinutes: 0, watchdogEnabled: false, stallMinutes: 0, etag: '' }
}

/**
 * The write for a room that has just been created. A job the operator never touched is left out instead of sent as
 * an explicit false, so it keeps inheriting appsettings: an override row has to say only what was chosen here.
 */
function automationForCreate(state: RoomAutomationState): RoomAutomationRequest {
  const request: RoomAutomationRequest = {}
  if (state.heartbeatEnabled || state.heartbeatMinutes > 0) {
    request.heartbeatEnabled = state.heartbeatEnabled
    request.heartbeatMinutes = state.heartbeatMinutes
  }
  if (state.watchdogEnabled || state.stallMinutes > 0) {
    request.watchdogEnabled = state.watchdogEnabled
    request.stallMinutes = state.stallMinutes
  }
  // The create form starts with no text at all, so anything in the field was typed here; a job whose text stayed
  // untouched sends nothing, which is what lets the room keep inheriting appsettings (issue 581).
  if (state.heartbeatPrompt) request.heartbeatPrompt = state.heartbeatPrompt
  if (state.watchdogMessage) request.watchdogMessage = state.watchdogMessage
  return request
}

/** Ceiling mirrored from RoomAutomationOverride.MaxTextLength; the server rejects a longer text with 400. */
const AUTOMATION_TEXT_MAX_LENGTH = 4000

/**
 * The automation write for an existing room (issue 581). The switches always go, because the form shows the
 * effective state; a text goes only if it actually moved - omitting the key keeps what is stored, so a field the
 * operator never edited must not pin a copy of the current default into the override row. That would detach the
 * room from future appsettings edits, which is the whole point of having no row.
 */
function automationPayload(
  state: RoomAutomationResponse,
  baseline: RoomAutomationResponse | null,
): RoomAutomationRequest {
  const request: RoomAutomationRequest = {
    heartbeatEnabled: state.heartbeatEnabled,
    heartbeatMinutes: state.heartbeatMinutes,
    watchdogEnabled: state.watchdogEnabled,
    stallMinutes: state.stallMinutes,
  }
  // Blank is a meaningful write: it clears the stored text so the default applies again.
  if ((state.heartbeatPrompt ?? '') !== (baseline?.heartbeatPrompt ?? '')) {
    request.heartbeatPrompt = state.heartbeatPrompt?.trim() ?? ''
  }
  if ((state.watchdogMessage ?? '') !== (baseline?.watchdogMessage ?? '')) {
    request.watchdogMessage = state.watchdogMessage?.trim() ?? ''
  }
  return request
}

interface RoomFormState {
  name: string
  maxConsecutiveTurns: number
  /** Empty = inherit the endpoint or global budget, 0 = unlimited. */
  maxTokensPerRun: string
  mentionOnly: boolean
  rules: string
  projectContext: string
  allowedFoldersText: string
  botIds: string[]
  pluginIds: string[]
  modelIdOverride: string
  botModelIdOverrides: Record<string, string>
}

function emptyRoomForm(defaultBots: BotResponse[]): RoomFormState {
  return {
    name: '',
    maxConsecutiveTurns: 50,
    maxTokensPerRun: '',
    mentionOnly: false,
    rules: '',
    projectContext: '',
    allowedFoldersText: '',
    botIds: defaultBots.filter((b) => b.isEnabled).map((b) => b.id),
    pluginIds: [],
    modelIdOverride: '',
    botModelIdOverrides: {},
  }
}

function roomToForm(room: RoomResponse): RoomFormState {
  return {
    name: room.name,
    maxConsecutiveTurns: room.maxConsecutiveTurns,
    maxTokensPerRun: room.maxTokensPerRun === null || room.maxTokensPerRun === undefined ? '' : String(room.maxTokensPerRun),
    mentionOnly: room.mentionOnly ?? false,
    rules: room.rules ?? '',
    projectContext: room.projectContext ?? '',
    allowedFoldersText: parsePluginBindings(room.allowedFoldersJson).join('\n'),
    botIds: room.bots.map((b) => b.id),
    pluginIds: parsePluginBindings(room.pluginBindingsJson),
    modelIdOverride: room.modelIdOverride ?? '',
    botModelIdOverrides: Object.fromEntries(
      room.bots.filter((b) => b.modelIdOverride).map((b) => [b.id, b.modelIdOverride as string]),
    ),
  }
}

export interface RoomsSettingsTabProps {
  rooms: RoomResponse[]
  bots: BotResponse[]
  plugins: PluginResponse[]
  onRoomsChange: (rooms: RoomResponse[]) => void
  initialEditRoomId?: string | null
}

export function RoomsSettingsTab({
  rooms,
  bots,
  plugins,
  onRoomsChange,
  initialEditRoomId,
}: RoomsSettingsTabProps) {
  const confirm = useConfirm()
  const askAboutBackupCopies = useBackupErasureOption()
  // Issue 717: the confirm `action` runs whenever the user answers, possibly after a
  // refresh replaced `rooms`; the write-back must resolve against the latest list.
  const roomsRef = useLatestValue(rooms)
  const initialRoom = initialEditRoomId
    ? rooms.find((room) => room.id === initialEditRoomId && !room.isDirect) ?? null
    : null
  const [editingId, setEditingId] = useState<string | null>(() => initialRoom?.id ?? null)
  const [isFormOpen, setIsFormOpen] = useState(() => initialRoom !== null)
  const [form, setForm] = useState<RoomFormState>(() =>
    initialRoom ? roomToForm(initialRoom) : emptyRoomForm(bots),
  )
  const [isSaving, setIsSaving] = useState(false)
  const [indexStatus, setIndexStatus] = useState<RoomIndexStatus | null>(null)
  const [isRefreshingIndex, setIsRefreshingIndex] = useState(false)
  const [folderBrowser, setFolderBrowser] = useState<FolderBrowseResponse | null>(null)
  const [isBrowsingFolders, setIsBrowsingFolders] = useState(false)
  const [browseError, setBrowseError] = useState<string | null>(null)
  // Per-room automation (issue 559). null = nothing loaded yet, so the section stays hidden; the baseline is the
  // value as it was when the form opened, and only a change against it is sent. The state carries the ETag of the
  // row it was read from, which the save sends as If-Match (issue 577).
  const [automation, setAutomation] = useState<RoomAutomationState | null>(null)
  const [automationBaseline, setAutomationBaseline] = useState<RoomAutomationResponse | null>(null)
  const [automationError, setAutomationError] = useState<string | null>(null)
  // Bumped by "Try again" so the effect below re-runs for the same room; without it the editor would have to be
  // closed and reopened to retry a read that failed (issue 620).
  const [automationAttempt, setAutomationAttempt] = useState(0)
  // The editor opens from two paths — the Edit button and initialEditRoomId — so the load lives in an effect
  // keyed on the opened room, not in the click handler (issue 559). A rejected read is reported instead of
  // swallowed, because hiding the section made an unreachable room look like a room with no automation (620).
  // The section is cleared by the code that changes the opened room or retries (openEditForm, openCreateForm,
  // closeForm, retryAutomation), not here: setState at the top of an effect starts a second render and let the
  // previous room's values be painted first (react/set-state-in-effect, issue 741).
  useEffect(() => {
    if (!isFormOpen || !editingId) return
    let cancelled = false
    void getRoomAutomation(editingId)
      .then((result) => {
        if (cancelled) return
        setAutomation(result)
        setAutomationBaseline(result)
      })
      .catch(() => {
        if (cancelled) return
        setAutomationError('The automation state for this room could not be loaded.')
      })
    return () => {
      cancelled = true
    }
  }, [isFormOpen, editingId, automationAttempt])

  function automationChanged() {
    if (automation === null || automationBaseline === null) return false
    return (
      automation.heartbeatEnabled !== automationBaseline.heartbeatEnabled ||
      automation.heartbeatMinutes !== automationBaseline.heartbeatMinutes ||
      automation.watchdogEnabled !== automationBaseline.watchdogEnabled ||
      automation.stallMinutes !== automationBaseline.stallMinutes ||
      // Issue 581: the text is part of the state a save may change; without this an edited prompt would be dropped
      // on save because the switches still match the baseline.
      (automation.heartbeatPrompt ?? '') !== (automationBaseline.heartbeatPrompt ?? '') ||
      (automation.watchdogMessage ?? '') !== (automationBaseline.watchdogMessage ?? '')
    )
  }

  async function openFolderBrowser(path?: string) {
    setIsBrowsingFolders(true)
    setBrowseError(null)
    try {
      const result = await browseFolders(path)
      setFolderBrowser(result)
    } catch (err) {
      setBrowseError(err instanceof Error ? err.message : 'Failed to browse folders.')
    } finally {
      setIsBrowsingFolders(false)
    }
  }

  function addSelectedFolder(folderPath: string) {
    setForm((f) => {
      const existing = f.allowedFoldersText
        .split(/\r?\n/)
        .map((l) => l.trim())
        .filter(Boolean)
      if (existing.some((p) => p.toLowerCase() === folderPath.toLowerCase())) {
        return f
      }
      return {
        ...f,
        allowedFoldersText: [...existing, folderPath].join('\n'),
      }
    })
    setFolderBrowser(null)
  }
  const [error, setError] = useState<string | null>(null)

  const groupRooms = rooms.filter((r) => !r.isDirect)
  const editingRoom = editingId ? groupRooms.find((r) => r.id === editingId) ?? null : null
  const duplicateNameIds = getDuplicateNameIds(groupRooms)

  async function handleCreateSquadRoom() {
    setError(null)
    setIsSaving(true)
    const squadNames = new Set(['ProductOwner', 'Architect', 'Developer', 'QAEngineer', 'SecurityEngineer'])
    const squadBotIds = bots
      .filter((b) => b.isEnabled && squadNames.has(b.name))
      .map((b) => b.id)
    const fallbackIds = squadBotIds.length > 0 ? squadBotIds : bots.filter((b) => b.isEnabled).map((b) => b.id)
    try {
      const created = await createRoom({
        name: '#delivery-squad',
        maxConsecutiveTurns: 8,
        botIds: fallbackIds,
      })
      onRoomsChange([...rooms, created])
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to create squad room.')
    } finally {
      setIsSaving(false)
    }
  }

  function openCreateForm() {
    setEditingId(null)
    setForm(emptyRoomForm(bots))
    setIndexStatus(null)
    // Both jobs off is the starting point, not "unknown": there is nothing stored to read yet, and the switches
    // show what a room with no override row resolves to (issue 635).
    setAutomation(unsetAutomation())
    setAutomationBaseline(null)
    setAutomationError(null)
    setError(null)
    setIsFormOpen(true)
  }

  function openEditForm(room: RoomResponse) {
    setEditingId(room.id)
    setForm(roomToForm(room))
    setIndexStatus(null)
    setAutomation(null)
    setAutomationBaseline(null)
    setAutomationError(null)
    setError(null)
    if (parsePluginBindings(room.allowedFoldersJson).length > 0) {
      void getRoomIndexStatus(room.id)
        .then(setIndexStatus)
        .catch(() => {})
    }
    setIsFormOpen(true)
  }

  function closeForm() {
    setIsFormOpen(false)
    setEditingId(null)
    setAutomation(null)
    setAutomationBaseline(null)
    setAutomationError(null)
    setError(null)
  }

  // "Try again" for a read that failed (issue 620). It clears the stale error and falls back to the loading
  // notice before bumping the attempt, because the load effect no longer resets them itself (issue 741).
  function retryAutomation() {
    setAutomation(null)
    setAutomationBaseline(null)
    setAutomationError(null)
    setAutomationAttempt((n) => n + 1)
  }

  function toggleBot(botId: string) {
    setForm((prev) => ({
      ...prev,
      botIds: prev.botIds.includes(botId)
        ? prev.botIds.filter((id) => id !== botId)
        : [...prev.botIds, botId],
    }))
  }

  function togglePlugin(pluginId: string) {
    setForm((prev) => ({
      ...prev,
      pluginIds: prev.pluginIds.includes(pluginId)
        ? prev.pluginIds.filter((id) => id !== pluginId)
        : [...prev.pluginIds, pluginId],
    }))
  }

  async function handleSubmit(e: FormEvent) {
    e.preventDefault()
    // aria-disabled keeps focus on the button while saving, so a second activation is ignored here (issue 409).
    if (isSaving) return
    setError(null)

    const trimmedName = form.name.trim()
    const duplicateRoom = findDuplicateName(groupRooms, trimmedName, editingId)
    if (duplicateRoom) {
      setError(`A room named "${duplicateRoom.name}" already exists. Edit that room or choose a unique name.`)
      return
    }

    setIsSaving(true)
    const parsedTurns = Number(form.maxConsecutiveTurns)
    const maxTurns = Number.isNaN(parsedTurns) ? 50 : Math.min(100, Math.max(0, parsedTurns))
    // Empty = inherit (-1), 0 = unlimited, otherwise an override of the endpoint and global budgets.
    const maxTokensPerRun = form.maxTokensPerRun.trim() === '' ? -1 : Math.max(0, Math.floor(Number(form.maxTokensPerRun) || 0))
    const pluginBindingsJson = JSON.stringify(form.pluginIds)
    const allowedFoldersJson = JSON.stringify(
      form.allowedFoldersText
        .split(/\r?\n/)
        .map((line) => line.trim())
        .filter(Boolean),
    )
    const modelIdOverride = form.modelIdOverride.trim()
    // Only assigned bots with a non-blank model; a missing bot clears its override.
    const botModelIdOverrides = Object.fromEntries(
      form.botIds
        .map((id) => [id, form.botModelIdOverrides[id]?.trim() ?? ''])
        .filter(([, model]) => model),
    )

    // Declared outside the branches: the create path saves automation after the room row exists, so its failure
    // has to survive to the message below closeForm() (issue 635).
    let createAutomationFailure: string | null = null

    try {
      if (editingId) {
        let updated = await updateRoom(editingId, {
          name: trimmedName,
          maxConsecutiveTurns: maxTurns,
          maxTokensPerRun,
          mentionOnly: form.mentionOnly,
          rules: form.rules.trim(),
          projectContext: form.projectContext.trim(),
          pluginBindingsJson,
          allowedFoldersJson,
          modelIdOverride,
        })
        updated = await updateRoomBots(editingId, form.botIds, botModelIdOverrides)
        // Saved separately from the room row: a failure here must not pretend the whole edit was lost.
        // The message is set after closeForm(), which clears the error itself (issue 559).
        let automationFailure: string | null = null
        let automationConflict = false
        // A rejected text (missing marker, too long) is fixable in place, so the editor must stay open with the
        // draft and the server's own reason; "the settings were not saved" alone would send the user back to square
        // one (issue 581).
        let automationInvalid = false
        if (automationChanged() && automation !== null) {
          try {
            const { etag, ...state } = automation
            // Only the texts that actually moved are sent, so an untouched one keeps inheriting appsettings
            // instead of being pinned into this room's override row (issue 581).
            const saved = await updateRoomAutomation(
              editingId,
              automationPayload(state, automationBaseline),
              etag || null,
            )
            setAutomation(saved)
            setAutomationBaseline(saved)
          } catch (err) {
            if (err instanceof ApiError && err.status === 409) {
              // Another tab's save landed after this form loaded, so this one's edit was refused rather than
              // silently overwriting it (issue 577). The form stays open and shows the current state, which the
              // user can re-apply their change onto.
              automationConflict = true
              // Awaited, not fired and forgotten: an un-awaited reload could land after the user's next save and
              // clobber the state that save just wrote (issue 577). If it fails, say so instead of claiming the
              // current state is on screen, and keep the tag this form loaded with so a retry can still succeed.
              automationFailure =
                "Another change to this room's automation landed first, so yours was not saved. Apply your change again and save."
              try {
                const latest = await getRoomAutomation(editingId)
                setAutomation(latest)
                setAutomationBaseline(latest)
                automationFailure =
                  "Another change to this room's automation landed first, so yours was not saved. The current state is shown; apply your change again and save."
              } catch {
                // The stale form stays as it is; the message above already tells the truth about it.
              }
            } else if (err instanceof ApiError && err.status === 400) {
              automationInvalid = true
              automationFailure = err.message
            } else {
              automationFailure = 'The room was saved, but the automation settings were not. Try again.'
            }
          }
        }
        onRoomsChange(rooms.map((r) => (r.id === editingId ? updated : r)))
        if (automationConflict || automationInvalid) {
          setError(automationFailure)
          return
        }
        closeForm()
        if (automationFailure) setError(automationFailure)
        return
      } else {
        const created = await createRoom({
          name: trimmedName,
          maxConsecutiveTurns: maxTurns,
          maxTokensPerRun,
          mentionOnly: form.mentionOnly,
          rules: form.rules.trim(),
          projectContext: form.projectContext.trim(),
          botIds: form.botIds,
          pluginBindingsJson,
          allowedFoldersJson,
          modelIdOverride,
          botModelIdOverrides,
        })
        // A job chosen here is written through the same endpoint the edit form uses, so a room has one way to be
        // configured; a job left untouched is not sent at all, so appsettings keeps deciding it (issue 635).
        const automationRequest = automation === null ? {} : automationForCreate(automation)
        if (Object.keys(automationRequest).length > 0) {
          try {
            await updateRoomAutomation(created.id, automationRequest)
          } catch (err) {
            // The room exists even though this write failed, so it is added to the list and only the automation
            // part is reported as lost.
            createAutomationFailure =
              err instanceof Error && err.message
                ? err.message
                : 'The room was created, but its automation settings were not.'
          }
        }
        onRoomsChange([...rooms, created])
      }
      closeForm()
      // Set after closeForm(), which clears the error itself (same order the edit path uses, issue 559).
      if (createAutomationFailure !== null) setError(createAutomationFailure)
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save room.')
    } finally {
      setIsSaving(false)
    }
  }

  async function handleDelete(room: RoomResponse) {
    await confirm({
      title: `Delete the room ${room.name}?`,
      message: 'The room and its message history are removed.',
      confirmLabel: 'Delete room',
      action: async () => {
        setError(null)
        try {
          // Asked after the delete was confirmed and before the request, so a failed delete
          // never cost the user a restore point; the names are the snapshot the server may remove (#598).
          const backupCopyNames = await askAboutBackupCopies()
          await deleteRoom(room.id, backupCopyNames)
          onRoomsChange(roomsRef.current.filter((r) => r.id !== room.id))
          if (editingId === room.id) {
            closeForm()
          }
        } catch (err) {
          setError(err instanceof Error ? err.message : 'Failed to delete room.')
        }
      },
    })
  }

  async function handleArchive(room: RoomResponse) {
    setError(null)
    try {
      const updated = await archiveRoom(room.id, !room.isArchived)
      onRoomsChange(rooms.map((current) => current.id === room.id ? updated : current))
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to update room archive status.')
    }
  }

  return (
    <div className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-semibold text-slate-900">Chat Rooms</h2>
          <p className="text-sm text-slate-500">
            Configure rooms, assigned bots, shared room plugins, and turn limits.
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            onClick={() => void handleCreateSquadRoom()}
            disabled={isSaving}
            className="inline-flex items-center gap-1.5 rounded-lg border border-emerald-200 bg-emerald-50 px-3 py-2 text-sm font-medium text-emerald-700 hover:bg-emerald-100 disabled:opacity-60"
          >
            + Delivery Squad
          </button>
          <button
            type="button"
            onClick={openCreateForm}
            className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3.5 py-2 text-sm font-medium text-white shadow-xs hover:bg-indigo-700"
          >
            <Plus className="h-4 w-4" />
            New Room
          </button>
        </div>
      </div>

      {!isFormOpen && error && (
        <div
          role="alert"
          className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
        >
          {error}
        </div>
      )}

      {isFormOpen && (
        <SettingsFormDialog
          open
          title={editingId ? `Edit ${editingRoom?.name ?? 'Room'}` : 'Add Chat Room'}
          onClose={closeForm}
          dirtyValue={serializeForm({ form, automationChanged: automationChanged() })}
          formKey={editingId ?? 'new'}
          suspendClose={folderBrowser !== null}
          error={error}
          size="xl"
        >
          {(api) => (
            <form onSubmit={handleSubmit} className="space-y-4">

          <div className="grid gap-4 sm:grid-cols-2">
            <div>
              <label htmlFor="room-name" className="block text-sm font-medium text-slate-700">
                Room Name
              </label>
              <input
                id="room-name"
                type="text"
                required
                value={form.name}
                onChange={(e) => setForm((f) => ({ ...f, name: e.target.value }))}
                placeholder="#engineering"
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
            </div>

            <div>
              <label htmlFor="room-max-turns" className="block text-sm font-medium text-slate-700">
                Max Consecutive Turns (0 = global limit)
              </label>
              <input
                id="room-max-turns"
                type="number"
                min={0}
                max={100}
                value={form.maxConsecutiveTurns}
                onChange={(e) => {
                  const raw = Number(e.target.value)
                  setForm((f) => ({ ...f, maxConsecutiveTurns: Number.isNaN(raw) ? 0 : raw }))
                }}
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
              {form.maxConsecutiveTurns === 0 && (
                <p className="mt-1 text-xs text-slate-500">
                  Uses the global turn limit (Limits:MaxTurnsPerRun); loop supervision stays on.
                </p>
              )}
            </div>
            <div>
              <label htmlFor="room-max-tokens" className="block text-sm font-medium text-slate-700">
                Max Tokens per Run
              </label>
              <input
                id="room-max-tokens"
                type="number"
                min={0}
                value={form.maxTokensPerRun}
                placeholder="Endpoint or global default"
                aria-describedby="room-max-tokens-help"
                onChange={(e) => setForm((f) => ({ ...f, maxTokensPerRun: e.target.value }))}
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
              />
              <p id="room-max-tokens-help" className="mt-1 text-xs text-slate-500">0 = unlimited, empty = use the endpoint or global default. Overrides both, up or down.</p>
            </div>
            <div className="flex items-end">
              <label className="inline-flex items-center gap-2 text-sm text-slate-700">
                <input
                  type="checkbox"
                  checked={form.mentionOnly}
                  onChange={(e) => setForm((f) => ({ ...f, mentionOnly: e.target.checked }))}
                />
                Reply only to @mentions (no autonomous bot replies)
              </label>
            </div>
          </div>

          <div>
            <label htmlFor="room-rules" className="block text-sm font-medium text-slate-700">
              Room rules / instructions (optional)
            </label>
            <textarea
              id="room-rules"
              rows={4}
              maxLength={4000}
              value={form.rules}
              onChange={(e) => setForm((f) => ({ ...f, rules: e.target.value }))}
              placeholder="e.g. Answer in Italian. Changes to production always need approval."
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
            <p className="mt-1 text-xs text-slate-500">
              Every bot in this room follows these rules. They override each bot&apos;s own prompt, never the platform safety rules.
            </p>
          </div>

          <div>
            <label htmlFor="room-project-context" className="block text-sm font-medium text-slate-700">
              Project context (optional)
            </label>
            <textarea
              id="room-project-context"
              rows={4}
              maxLength={4000}
              value={form.projectContext}
              onChange={(e) => setForm((f) => ({ ...f, projectContext: e.target.value }))}
              placeholder="e.g. .NET 11 API and React client. Prefer focused changes; validate backend with dotnet test."
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
            <p className="mt-1 text-xs text-slate-500">
              Shared only with bots in this room. Add the stack, layout, conventions, or expected checks; this does not enable tools or change approvals.
            </p>
          </div>

          <div>
            <label htmlFor="room-model-override" className="block text-sm font-medium text-slate-700">
              Room model override (optional)
            </label>
            <input
              id="room-model-override"
              type="text"
              value={form.modelIdOverride}
              onChange={(e) => setForm((f) => ({ ...f, modelIdOverride: e.target.value }))}
              placeholder="e.g. gpt-4o"
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
            <p className="mt-1 text-xs text-slate-500">
              Used by every bot in this room instead of its own model. Leave empty to use each bot&apos;s model or endpoint default.
            </p>
          </div>

          <div>
            <div className="flex items-center justify-between gap-2">
              <label htmlFor="room-allowed-folders" className="block text-sm font-medium text-slate-700">
                Allowed folders (optional, one path per line)
              </label>
              <button
                type="button"
                onClick={() => void openFolderBrowser()}
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 hover:bg-slate-50"
              >
                <FolderOpen className="h-3.5 w-3.5" />
                Browse...
              </button>
            </div>
            <textarea
              id="room-allowed-folders"
              rows={3}
              value={form.allowedFoldersText}
              onChange={(e) => setForm((f) => ({ ...f, allowedFoldersText: e.target.value }))}
              placeholder="e.g. D:\Git\MyProject"
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 font-mono text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
            />
            <p className="mt-1 text-xs text-slate-500">
              Bots in this room get built-in read-only filesystem tools scoped to these folders without needing an MCP server.
            </p>
            {editingId && form.allowedFoldersText.trim().length > 0 && (
              <div className="mt-2 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-slate-200 bg-slate-50 px-3 py-2 text-xs text-slate-600">
                <div>
                  {indexStatus?.errorMessage && indexStatus.state === 'Error' ? (
                    <span className="text-red-600">Index error: {indexStatus.errorMessage}</span>
                  ) : indexStatus ? (
                    <span>
                      Code index: <strong>{indexStatus.indexedFileCount}</strong> files
                      {indexStatus.lastIndexedAt
                        ? ` (updated ${new Date(indexStatus.lastIndexedAt).toLocaleTimeString()})`
                        : ''}
                      {indexStatus.errorMessage ? `. ${indexStatus.errorMessage}` : ''}
                    </span>
                  ) : (
                    <span>Code index: not yet indexed</span>
                  )}
                </div>
                <button
                  type="button"
                  disabled={isRefreshingIndex}
                  onClick={async () => {
                    setIsRefreshingIndex(true)
                    try {
                      const status = await refreshRoomIndex(editingId)
                      setIndexStatus(status)
                    } catch (err) {
                      setError(err instanceof Error ? err.message : 'Failed to refresh code index.')
                    } finally {
                      setIsRefreshingIndex(false)
                    }
                  }}
                  className="rounded border border-slate-300 bg-white px-2.5 py-1 font-medium text-slate-700 hover:bg-slate-100 disabled:opacity-50"
                >
                  {isRefreshingIndex ? 'Indexing...' : 'Refresh Index'}
                </button>
              </div>
            )}
          </div>

          {editingId && automationError !== null && (
            <div
              role="alert"
              className="rounded-lg border border-red-200 bg-red-50 px-4 py-2.5 text-sm text-red-700"
            >
              {automationError}
              <button
                type="button"
                onClick={retryAutomation}
                className="mt-2 block rounded-lg border border-red-300 bg-white px-2.5 py-1 text-xs font-medium text-red-700 hover:bg-red-100"
              >
                Try again
              </button>
            </div>
          )}

          {editingId && automation === null && automationError === null && (
            <div role="status" aria-busy="true" className="rounded-lg border border-slate-200 bg-slate-50 px-4 py-2.5 text-sm text-slate-600">
              Loading the automation state for this room...
            </div>
          )}

          {automation !== null && (
            <fieldset className="rounded-lg border border-slate-200 p-3">
              <legend className="px-1 text-sm font-medium text-slate-700">Room automation</legend>
              <p className="text-xs text-slate-500">
                Runs without waiting for a message. Defaults come from appsettings; changes apply on the next tick, no restart.
              </p>
              {!automation.heartbeatEnabled && !automation.watchdogEnabled && (
                // The edit form reads the server's effective state, so it can state the consequence outright. The
                // create form has sent nothing yet, so an appsettings default can still turn a job on there and the
                // wording has to stay conditional (issue 635).
                <p className="mt-1 text-xs text-slate-500">
                  {editingId
                    ? 'Both jobs are off, so this room will not resume on its own.'
                    : 'Left as it is, this room will not resume on its own unless the appsettings defaults turn a job on.'}
                </p>
              )}
              <div className="mt-2 space-y-3">
                <div>
                  <label className="flex items-center gap-2 text-sm text-slate-700">
                    <input
                      type="checkbox"
                      aria-label="Heartbeat: prompt the bots on a schedule"
                      checked={automation.heartbeatEnabled}
                      onChange={(e) => setAutomation((a) => (a ? { ...a, heartbeatEnabled: e.target.checked, heartbeatMinutes: intervalFor(e.target.checked, a.heartbeatMinutes, 30) } : a))}
                    />
                    Heartbeat: prompt the bots on a schedule
                  </label>
                  {automation.heartbeatEnabled && (
                    <label className="mt-1 flex items-center gap-2 pl-6 text-xs text-slate-600">
                      Every
                      <input
                        type="number"
                        min={1}
                        max={1440}
                        aria-label="Heartbeat interval in minutes"
                        value={automation.heartbeatMinutes}
                        onChange={(e) => setAutomation((a) => (a ? { ...a, heartbeatMinutes: clampInterval(e.target.value) } : a))}
                        className="w-20 rounded-lg border border-slate-300 px-2 py-1 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                      />
                      minutes
                    </label>
                  )}
                  {automation.heartbeatEnabled && (
                    <div className="mt-2 pl-6">
                      <label htmlFor="heartbeat-prompt" className="block text-xs text-slate-600">
                        Heartbeat prompt text
                      </label>
                      <textarea
                        id="heartbeat-prompt"
                        rows={3}
                        maxLength={AUTOMATION_TEXT_MAX_LENGTH}
                        value={automation.heartbeatPrompt ?? ''}
                        onChange={(e) => setAutomation((a) => (a ? { ...a, heartbeatPrompt: e.target.value } : a))}
                        placeholder="What the room is asked when nothing is happening. Must contain 'IDLE:'."
                        className="mt-1 w-full rounded-lg border border-slate-300 px-2 py-1.5 text-xs text-slate-900 focus:border-indigo-500 focus:outline-none"
                      />
                      <p className="mt-1 text-xs text-slate-500">
                        Needs the marker <code>IDLE:</code>, because the automation reads it back from the replies.
                        Empty to use the default; the app always adds the <code>[heartbeat]</code> prefix.
                      </p>
                    </div>
                  )}
                </div>
                <div>
                  <label className="flex items-center gap-2 text-sm text-slate-700">
                    <input
                      type="checkbox"
                      checked={automation.watchdogEnabled}
                      onChange={(e) => setAutomation((a) => (a ? { ...a, watchdogEnabled: e.target.checked, stallMinutes: intervalFor(e.target.checked, a.stallMinutes, 10) } : a))}
                    />
                    Stall watchdog: nudge when a reply stalls
                  </label>
                  {automation.watchdogEnabled && (
                    <label className="mt-1 flex items-center gap-2 pl-6 text-xs text-slate-600">
                      After
                      <input
                        type="number"
                        min={1}
                        max={1440}
                        aria-label="Stall watchdog threshold in minutes"
                        value={automation.stallMinutes}
                        onChange={(e) => setAutomation((a) => (a ? { ...a, stallMinutes: clampInterval(e.target.value) } : a))}
                        className="w-20 rounded-lg border border-slate-300 px-2 py-1 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                      />
                      minutes idle
                    </label>
                  )}
                  {automation.watchdogEnabled && (
                    <div className="mt-2 pl-6">
                      <label htmlFor="watchdog-message" className="block text-xs text-slate-600">
                        Stall watchdog message text
                      </label>
                      <textarea
                        id="watchdog-message"
                        rows={3}
                        maxLength={AUTOMATION_TEXT_MAX_LENGTH}
                        value={automation.watchdogMessage ?? ''}
                        onChange={(e) => setAutomation((a) => (a ? { ...a, watchdogMessage: e.target.value } : a))}
                        placeholder="What an idle room is nudged with. Must contain 'IDLE:' and 'NEEDS-USER:'."
                        className="mt-1 w-full rounded-lg border border-slate-300 px-2 py-1.5 text-xs text-slate-900 focus:border-indigo-500 focus:outline-none"
                      />
                      <p className="mt-1 text-xs text-slate-500">
                        Needs the markers <code>IDLE:</code> and <code>NEEDS-USER:</code>; <code>{'{idle}'}</code>{' '}
                        is replaced with the minutes the room has waited. Empty to use the default, and the app always
                        adds the <code>[watchdog]</code> prefix.
                      </p>
                    </div>
                  )}
                </div>
              </div>
            </fieldset>
          )}

          <div>
            <span className="block text-sm font-medium text-slate-700">Assigned Bots</span>
            {bots.length === 0 ? (
              <p className="mt-1 text-xs text-slate-400">No bots configured.</p>
            ) : (
              <div className="mt-2 grid gap-2 sm:grid-cols-2">
                {bots.map((bot) => (
                  <label
                    key={bot.id}
                    className="flex cursor-pointer items-center gap-2.5 rounded-lg border border-slate-200 px-3 py-2 text-sm hover:bg-slate-50"
                  >
                    <input
                      type="checkbox"
                      aria-label={`Assign bot ${bot.name} to room`}
                      checked={form.botIds.includes(bot.id)}
                      onChange={() => toggleBot(bot.id)}
                    />
                    <BotAvatar
                      name={bot.name}
                      avatarIcon={bot.avatarIcon}
                      avatarColor={bot.avatarColor}
                      size="sm"
                    />
                    <span className="truncate font-medium text-slate-800">{bot.name}</span>
                  </label>
                ))}
              </div>
            )}
            {bots.some((bot) => form.botIds.includes(bot.id)) && (
              <div className="mt-3 space-y-2">
                <span className="block text-xs font-medium text-slate-700">
                  Per-bot model overrides (optional, win over the room model)
                </span>
                {bots
                  .filter((bot) => form.botIds.includes(bot.id))
                  .map((bot) => (
                    <div key={bot.id} className="flex items-center gap-2">
                      <span className="w-32 shrink-0 truncate text-xs text-slate-600">{bot.name}</span>
                      <input
                        type="text"
                        aria-label={`Model override for ${bot.name}`}
                        value={form.botModelIdOverrides[bot.id] ?? ''}
                        onChange={(e) =>
                          setForm((f) => ({
                            ...f,
                            botModelIdOverrides: { ...f.botModelIdOverrides, [bot.id]: e.target.value },
                          }))
                        }
                        placeholder="Inherit"
                        className="w-full rounded-lg border border-slate-300 px-3 py-1.5 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none"
                      />
                    </div>
                  ))}
              </div>
            )}
          </div>

          <div>
            <span className="block text-sm font-medium text-slate-700">
              Room Plugins (available to all bots in this room)
            </span>
            {plugins.length === 0 ? (
              <p className="mt-1 text-xs text-slate-400">No plugins configured.</p>
            ) : (
              <div className="mt-2 grid gap-2 sm:grid-cols-2">
                {plugins.map((plugin) => (
                  <label
                    key={plugin.id}
                    className="flex cursor-pointer items-center justify-between gap-2 rounded-lg border border-slate-200 px-3 py-2 text-sm hover:bg-slate-50"
                  >
                    <span className="flex min-w-0 items-center gap-2">
                      <input
                        type="checkbox"
                        aria-label={`Assign plugin ${plugin.name} to room`}
                        checked={form.pluginIds.includes(plugin.id)}
                        onChange={() => togglePlugin(plugin.id)}
                      />
                      <span className="truncate font-medium text-slate-800">{plugin.name}</span>
                    </span>
                    <span className="rounded bg-slate-100 px-1.5 py-0.5 text-xs text-slate-600">
                      {plugin.kind}
                    </span>
                  </label>
                ))}
              </div>
            )}
          </div>

          <div className="flex flex-wrap items-center justify-end gap-2 pt-2">
            <button
              type="button"
              onClick={api.requestClose}
              className="rounded-lg border border-slate-300 px-4 py-2 text-sm font-medium text-slate-600 hover:bg-slate-50"
            >
              Cancel
            </button>
            <button
              type="submit"
              aria-disabled={isSaving || undefined}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60 aria-disabled:opacity-60"
            >
              {isSaving ? 'Saving...' : editingId ? 'Save Room' : 'Create Room'}
            </button>
          </div>
            </form>
          )}
        </SettingsFormDialog>
      )}

      {isFormOpen && folderBrowser && (
        <SlideOver
          isOpen
          onClose={() => setFolderBrowser(null)}
          title="Select folder"
          size="md"
        >
          <div className="flex items-center justify-between gap-2 text-xs text-slate-600">
            <span className="truncate font-mono">
              {folderBrowser.currentPath || 'Drives'}
            </span>
            {folderBrowser.currentPath && (
              <button
                type="button"
                disabled={isBrowsingFolders}
                onClick={() => void openFolderBrowser(folderBrowser.parentPath ?? undefined)}
                className="shrink-0 rounded border border-slate-300 px-2 py-1 hover:bg-slate-50 disabled:opacity-50"
              >
                Up
              </button>
            )}
          </div>

          {browseError && (
            <p role="alert" className="mt-2 text-xs text-red-600">{browseError}</p>
          )}

          <div className="mt-2 max-h-64 overflow-y-auto rounded-lg border border-slate-200 divide-y divide-slate-100">
            {folderBrowser.folders.length === 0 ? (
              <p className="p-3 text-xs text-slate-400">No subfolders.</p>
            ) : (
              folderBrowser.folders.map((entry) => (
                <button
                  key={entry.fullPath}
                  type="button"
                  disabled={isBrowsingFolders}
                  onClick={() => void openFolderBrowser(entry.fullPath)}
                  className="flex w-full items-center gap-2 px-3 py-2 text-left text-sm text-slate-700 hover:bg-slate-50"
                >
                  <Folder className="h-4 w-4 shrink-0 text-amber-500" />
                  <span className="truncate">{entry.name}</span>
                </button>
              ))
            )}
          </div>

          <div className="mt-3 flex justify-end gap-2">
            <button
              type="button"
              onClick={() => setFolderBrowser(null)}
              className="rounded-lg border border-slate-300 px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50"
            >
              Cancel
            </button>
            {folderBrowser.currentPath && (
              <button
                type="button"
                onClick={() => addSelectedFolder(folderBrowser.currentPath)}
                className="rounded-lg bg-indigo-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-indigo-700"
              >
                Add This Folder
              </button>
            )}
          </div>
        </SlideOver>
      )}

      <div className="space-y-3">
        {groupRooms.length === 0 ? (
          <div className="rounded-xl border border-dashed border-slate-300 bg-white p-8 text-center text-sm text-slate-500">
            No chat rooms configured yet. Click &ldquo;New Room&rdquo; to add one.
          </div>
        ) : (
          groupRooms.map((room) => {
            const roomPluginIds = parsePluginBindings(room.pluginBindingsJson)
            const roomPlugins = plugins.filter(
              (p) => roomPluginIds.includes(p.id) || roomPluginIds.includes(p.name),
            )
            return (
              <div
                key={room.id}
                className="flex flex-wrap items-center justify-between gap-4 rounded-xl border border-slate-200 bg-white p-4 shadow-xs"
              >
                <div className="min-w-0 space-y-1.5">
                  <div className="flex flex-wrap items-center gap-2">
                    <Hash className="h-4 w-4 text-slate-400" />
                    <span className="font-semibold text-slate-900">{room.name}</span>
                    <span
                      className={`rounded-full px-2 py-0.5 text-xs font-medium ${
                        room.isArchived
                          ? 'bg-slate-200 text-slate-700'
                          : 'bg-emerald-50 text-emerald-700'
                      }`}
                    >
                      {room.isArchived ? 'Archived' : 'Active'}
                    </span>
                    {duplicateNameIds.has(room.id) && (
                      <span
                        title="Rename this room or edit the other room with the same name."
                        className="rounded-full bg-amber-100 px-2 py-0.5 text-xs font-medium text-amber-800"
                      >
                        Duplicate name
                      </span>
                    )}
                    <span className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600">
                      {room.maxConsecutiveTurns === 0
                        ? 'Max turns: global limit (loop-supervised)'
                        : `Max turns: ${room.maxConsecutiveTurns}`}
                      {room.maxTokensPerRun === 0 ? ' · Max tokens: unlimited' : room.maxTokensPerRun ? ` · Max tokens: ${room.maxTokensPerRun}` : ''}
                    </span>
                  </div>
                  <div className="flex flex-wrap items-center gap-1.5 text-xs text-slate-600">
                    {room.bots.length === 0 ? (
                      <span className="text-slate-400">No bots assigned</span>
                    ) : (
                      room.bots.map((bot) => (
                        <span
                          key={bot.id}
                          className="inline-flex items-center gap-1 rounded-full border border-slate-200 bg-slate-50 px-2 py-0.5"
                        >
                          <BotAvatar
                            name={bot.name}
                            avatarIcon={bot.avatarIcon}
                            avatarColor={bot.avatarColor}
                            size="sm"
                          />
                          {bot.name}
                        </span>
                      ))
                    )}
                    {roomPlugins.map((plugin) => (
                      <span
                        key={plugin.id}
                        className="inline-flex items-center gap-1 rounded-full bg-indigo-50 px-2 py-0.5 text-indigo-700"
                      >
                        <Plug className="h-3 w-3" />
                        {plugin.name}
                      </span>
                    ))}
                  </div>
                </div>

                <div className="flex flex-wrap items-center gap-2">
                  <button
                    type="button"
                    aria-label={`Edit ${room.name}`}
                    onClick={() => openEditForm(room)}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-600 hover:bg-slate-50 hover:text-slate-900"
                  >
                    <Pencil className="h-3.5 w-3.5" />
                    Edit
                  </button>
                  <button
                    type="button"
                    aria-label={`${room.isArchived ? 'Unarchive' : 'Archive'} ${room.name}`}
                    onClick={() => void handleArchive(room)}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-600 hover:bg-slate-50 hover:text-slate-900"
                  >
                    <Archive className="h-3.5 w-3.5" />
                    {room.isArchived ? 'Unarchive' : 'Archive'}
                  </button>
                  <button
                    type="button"
                    aria-label={`Delete ${room.name}`}
                    onClick={() => void handleDelete(room)}
                    disabled={groupRooms.length <= 1}
                    className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-500 hover:border-red-200 hover:bg-red-50 hover:text-red-600 disabled:opacity-40"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    Delete
                  </button>
                </div>
              </div>
            )
          })
        )}
      </div>
    </div>
  )
}
