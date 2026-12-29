import { useEffect, useId, useState } from 'react'
import {
  ApiError,
  createChatBridgePairingCode,
  fetchAppSettings,
  fetchChatBridgeSettings,
  fetchRooms,
  updateAppSettings,
  updateChatBridgeSettings,
} from '../../api/client'
import type { ApprovalPolicy, ChatBridgeSettings, RoomResponse } from '../../types/api'
import { DevicesCard } from './DevicesCard'
import { ManagedSettingsCard } from './ManagedSettingsCard'

type LoadSection = 'appSettings' | 'bridge' | 'rooms'

/** The three reads below are independent, so each one owns its value and its failure message. */
function failureMessage(err: unknown, fallback: string) {
  return err instanceof Error && err.message ? err.message : fallback
}

export function SettingsGeneralTab() {
  const [keepAwake, setKeepAwake] = useState<boolean | null>(null)
  const [error, setError] = useState<string | null>(null)
  /**
   * Which settings an administrator pinned, from the same response as `keepAwake` (#830). `null` means the read
   * has not answered yet or failed, and an unanswered read must not render anything as managed or as unlocked.
   */
  const [lockedKeys, setLockedKeys] = useState<string[] | null>(null)
  const [approvalFloor, setApprovalFloor] = useState<ApprovalPolicy | null>(null)
  const [rooms, setRooms] = useState<RoomResponse[] | null>(null)
  const [bridge, setBridge] = useState<ChatBridgeSettings | null>(null)
  const [loadErrors, setLoadErrors] = useState<Partial<Record<LoadSection, string>>>({})
  const [botToken, setBotToken] = useState('')
  const [allowedChats, setAllowedChats] = useState('')
  /**
   * Whether the user typed in "Allowed chat IDs" since the last server answer. A chat paired through `/pair` is added
   * on the server only, so an untouched field must not be sent back: it is stale and would delete that chat (#966).
   */
  const [allowedChatsEdited, setAllowedChatsEdited] = useState(false)
  /**
   * The list the admin had typed when a save conflicted (#977). The reload replaces the field with the server's list,
   * so without this the intended change is lost with only an error to explain it; it is kept until a save succeeds.
   */
  const [conflictDraft, setConflictDraft] = useState<string | null>(null)
  const [pairingCode, setPairingCode] = useState('')
  const [pairingExpiresAt, setPairingExpiresAt] = useState('')
  /** Disables "Save bridge" while its own PUT is in flight, so a slow save cannot queue a second one (#965). */
  const [savingBridge, setSavingBridge] = useState(false)

  const statusId = useId()
  const chatIdsHintId = useId()
  const chatIdsDraftId = useId()
  const writeCautionId = useId()
  const [retryKeys, setRetryKeys] = useState<Record<LoadSection, number>>({ appSettings: 0, bridge: 0, rooms: 0 })
  const { appSettings: appSettingsKey, bridge: bridgeKey, rooms: roomsKey } = retryKeys

  useEffect(() => {
    let cancelled = false
    fetchAppSettings()
      .then((appSettings) => {
        if (cancelled) return
        setKeepAwake(appSettings.keepAwakeEnabled)
        setLockedKeys(appSettings.lockedKeys ?? [])
        setApprovalFloor(appSettings.approvalEffectiveMinimumPolicy ?? null)
        setLoadErrors((current) => ({ ...current, appSettings: undefined }))
      })
      .catch((err: unknown) => {
        if (cancelled) return
        // A read that failed knows nothing: clear both answers so the tab claims neither "locked" nor "unlocked",
        // and let the existing role="alert" + Retry state say so (#830 AC: error must not read as unlocked).
        setLockedKeys(null)
        setApprovalFloor(null)
        setLoadErrors((current) => ({ ...current, appSettings: failureMessage(err, 'Failed to load the keep-awake setting.') }))
      })
    return () => { cancelled = true }
  }, [appSettingsKey])

  useEffect(() => {
    let cancelled = false
    fetchChatBridgeSettings()
      .then((bridgeSettings) => {
        if (cancelled) return
        setBridge(bridgeSettings)
        setAllowedChats(bridgeSettings.allowedChatIds.join(', '))
        setAllowedChatsEdited(false)
        setLoadErrors((current) => ({ ...current, bridge: undefined }))
      })
      .catch((err: unknown) => {
        if (!cancelled) setLoadErrors((current) => ({ ...current, bridge: failureMessage(err, 'Failed to load the Telegram bridge settings.') }))
      })
    return () => { cancelled = true }
  }, [bridgeKey])

  useEffect(() => {
    let cancelled = false
    fetchRooms()
      .then((loadedRooms) => {
        if (cancelled) return
        setRooms(loadedRooms.filter((room) => !room.isDirect && !room.isArchived))
        setLoadErrors((current) => ({ ...current, rooms: undefined }))
      })
      .catch((err: unknown) => {
        if (!cancelled) setLoadErrors((current) => ({ ...current, rooms: failureMessage(err, 'Failed to load the room list.') }))
      })
    return () => { cancelled = true }
  }, [roomsKey])

  function retry(section: LoadSection) {
    setError(null)
    setLoadErrors((current): Partial<Record<LoadSection, string>> => ({ ...current, [section]: undefined }))
    setRetryKeys((current): Record<LoadSection, number> => ({ ...current, [section]: current[section] + 1 }))
  }

  async function toggle(enabled: boolean) {
    setError(null)
    const previous = keepAwake
    setKeepAwake(enabled)
    try {
      await updateAppSettings({ keepAwakeEnabled: enabled })
    } catch (err) {
      setKeepAwake(previous)
      setError(err instanceof Error ? err.message : 'Failed to save the keep-awake setting.')
    }
  }

  async function saveBridge() {
    if (!bridge) return
    // aria-disabled keeps focus on the button while saving, so a second activation is ignored here (issue 409).
    if (savingBridge) return
    setError(null)
    setSavingBridge(true)
    const ids = allowedChats
      .split(',')
      .map((value) => Number(value.trim()))
      .filter((value) => Number.isSafeInteger(value) && value !== 0)
    try {
      const saved = await updateChatBridgeSettings({
        enabled: bridge.enabled,
        writeEnabled: bridge.writeEnabled,
        botToken: botToken.trim() || null,
        boundRoomId: bridge.boundRoomId ?? null,
        // Omitted when untouched, so the server keeps its own list including any chat paired after this form loaded (#966).
        allowedChatIds: allowedChatsEdited ? ids : undefined,
        // Sent even with an untouched list: only a present list is checked against it, and a save without it stays
        // unconditional (old clients, #977).
        allowedChatIdsTag: bridge.allowedChatIdsTag,
        allowedRoomIds: bridge.allowedRoomIds,
      })
      setBridge(saved)
      setAllowedChats(saved.allowedChatIds.join(', '))
      setAllowedChatsEdited(false)
      setConflictDraft(null)
      setBotToken('')
    } catch (err: unknown) {
      const conflictMessage = err instanceof ApiError && err.status === 409 ? err.message : null
      // A conflict means a chat paired while this form was open; any other failure means the PUT never landed. Either
      // way the typed list is stale, so reload the server answer: a retry must not resend a list that omits that chat
      // (#966 follow-up, #972) and the next save must carry a fresh tag (#577 pattern, #977).
      setError(conflictMessage ?? 'Failed to save the Telegram bridge setting.')
      // On a conflict the typed list is the only copy of the admin's intent, so keep it on screen instead of
      // discarding it with the reload. A failure that is not a conflict sends nothing, so nothing was intended.
      const discarded = conflictMessage !== null && allowedChatsEdited ? allowedChats : null
      try {
        const current = await fetchChatBridgeSettings()
        setBridge(current)
        setAllowedChats(current.allowedChatIds.join(', '))
        setAllowedChatsEdited(false)
        setConflictDraft(discarded)
      } catch {
        // A failed refresh leaves the form as it was; the error above already says the save did not happen.
        setConflictDraft(null)
      }
    } finally {
      setSavingBridge(false)
    }
  }

  async function createPairingCode() {
    setError(null)
    try {
      const created = await createChatBridgePairingCode()
      setPairingCode(created.code)
      setPairingExpiresAt(new Date(created.expiresAt).toLocaleTimeString())
      setBridge((current) => current ? { ...current, pairingCodeActive: true } : current)
    } catch {
      setError('Could not create a pairing code. Enable the bridge and save a bot token first.')
    }
  }

  const visibleRooms = rooms ?? []

  return (
    <div className="space-y-4">
      <section className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
        <h2 className="text-lg font-semibold text-slate-900">General</h2>
        <label className="mt-4 flex items-start gap-3 text-sm">
          <input
            type="checkbox"
            className="mt-0.5 h-4 w-4"
            checked={keepAwake ?? false}
            disabled={keepAwake === null}
            aria-describedby={keepAwake === null ? statusId : undefined}
            onChange={(e) => void toggle(e.target.checked)}
          />
          <span>
            <span className="font-medium text-slate-800">Keep Windows awake</span>
            <span className="block text-slate-500">
              Prevents sleep and the lock screen while the Asterly desktop app is running. Has no effect in the browser-only dev setup.
            </span>
          </span>
        </label>
        {keepAwake === null && !error && !loadErrors.appSettings && (
          <p id={statusId} role="status" className="mt-2 text-xs text-slate-500">
            Loading current value…
          </p>
        )}
        {keepAwake === null && loadErrors.appSettings && (
          <>
            <p role="alert" className="mt-2 text-sm text-red-700">{loadErrors.appSettings}</p>
            <p id={statusId} className="mt-1 text-xs text-slate-500">Current value unavailable.</p>
            <button
              type="button"
              onClick={() => retry('appSettings')}
              className="mt-3 rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800"
            >
              Retry
            </button>
          </>
        )}
      </section>

      <section className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
        <h2 className="text-lg font-semibold text-slate-900">Telegram bridge</h2>
        <p className="mt-1 text-sm text-slate-500">
          Outbound-only polling. The bridge has no public inbound endpoint and no shell or file commands.
        </p>
        {!bridge && loadErrors.bridge && (
          <>
            <p role="alert" className="mt-3 text-sm text-red-700">{loadErrors.bridge}</p>
            <button
              type="button"
              onClick={() => retry('bridge')}
              className="mt-3 rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800"
            >
              Retry
            </button>
          </>
        )}
        {!bridge && !loadErrors.bridge && (
          <p className="mt-3 text-xs text-slate-500">Loading Telegram bridge settings…</p>
        )}
        {!bridge && !loadErrors.bridge && loadErrors.rooms && (
          <div className="mt-3">
            <p role="alert" className="text-sm text-red-700">{loadErrors.rooms}</p>
            <button
              type="button"
              onClick={() => retry('rooms')}
              className="mt-2 rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800"
            >
              Retry
            </button>
          </div>
        )}
        {bridge && (
          <>
          <div className="mt-4 space-y-3">
          <label className="flex items-start gap-3 text-sm">
            <input
              type="checkbox"
              className="mt-1 h-4 w-4 shrink-0"
              checked={bridge.enabled}
              onChange={(event) => setBridge({ ...bridge, enabled: event.target.checked })}
            />
            <span className="font-medium text-slate-800">Enable Telegram bridge</span>
          </label>
          <div>
            <label className="flex items-start gap-3 text-sm">
              <input
                type="checkbox"
                className="mt-1 h-4 w-4 shrink-0"
                aria-describedby={writeCautionId}
                checked={bridge.writeEnabled}
                disabled={!bridge.enabled}
                onChange={(event) => setBridge({ ...bridge, writeEnabled: event.target.checked })}
              />
              <span className="font-medium text-slate-800">Allow Telegram messages to start room runs</span>
            </label>
            <p id={writeCautionId} className="mt-1 ml-7 rounded-md bg-amber-50 px-2 py-1 text-xs text-amber-900">
              Caution: an allowlisted chat can then drive this room&rsquo;s bots with their configured tools, including under Turbo Mode. Leave this off for status, stop, and notifications only.
            </p>
          </div>
          </div>
          <div className="mt-4 grid gap-4 md:grid-cols-2">
            <label className="text-sm">
              <span className="block font-medium text-slate-800">Bot token</span>
              <input
                type="password"
                value={botToken}
                onChange={(event) => setBotToken(event.target.value)}
                placeholder={bridge.tokenConfigured ? 'Saved token is masked' : 'Enter bot token'}
                className="mt-1 w-full rounded-md border border-slate-300 px-3 py-2"
              />
              {bridge.secretUnreadable && <span className="mt-1 block text-xs text-red-700">Saved token could not be decrypted.</span>}
            </label>
            <div className="text-sm">
              <label className="block">
                <span className="block font-medium text-slate-800">Allowed chat IDs</span>
                <input
                  value={allowedChats}
                  onChange={(event) => { setAllowedChats(event.target.value); setAllowedChatsEdited(true); setConflictDraft(null) }}
                  placeholder="123456789"
                  aria-describedby={conflictDraft ? `${chatIdsHintId} ${chatIdsDraftId}` : chatIdsHintId}
                  className="mt-1 w-full rounded-md border border-slate-300 px-3 py-2"
                />
              </label>
              {conflictDraft && (
                <p id={chatIdsDraftId} role="status" className="mt-1 rounded-md bg-slate-50 px-3 py-2 text-xs text-slate-800">
                  Your list was not saved. It was: <strong>{conflictDraft}</strong> &mdash; add what you wanted on top of the reloaded IDs and save again.
                </p>
              )}
              <p id={chatIdsHintId} className="mt-1 text-xs text-slate-500">
                Separate IDs with commas. Easier: click Create pairing code and send /pair from the chat &mdash; its ID appears here after you click Save bridge.
              </p>
            </div>
            <label className="text-sm md:col-span-2">
              <span className="block font-medium text-slate-800">Bound room</span>
              <select
                value={bridge.boundRoomId ?? ''}
                onChange={(event) => setBridge({ ...bridge, boundRoomId: event.target.value || null })}
                className="mt-1 w-full rounded-md border border-slate-300 bg-white px-3 py-2 text-slate-900"
              >
                <option value="">No room selected</option>
                {visibleRooms.map((room) => <option key={room.id} value={room.id}>{room.name}</option>)}
              </select>
            </label>
            <fieldset className="text-sm md:col-span-2">
              <legend className="font-medium text-slate-800">Allowed rooms for /room</legend>
              <p className="mt-1 text-slate-500">Choose rooms that Telegram may switch to. The bound room is also allowed when the list is not empty. With no rooms selected, switching is disabled.</p>
              {loadErrors.rooms && (
                <>
                  <p role="alert" className="mt-1 text-sm text-red-700">{loadErrors.rooms}</p>
                  <button
                    type="button"
                    onClick={() => retry('rooms')}
                    className="mt-2 rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800"
                  >
                    Retry
                  </button>
                </>
              )}
              {rooms === null && !loadErrors.rooms && <p className="mt-1 text-xs text-slate-500">Loading rooms…</p>}
              {rooms !== null && visibleRooms.length === 0 && <p className="mt-1 text-slate-500">No rooms available.</p>}
              {visibleRooms.map((room) => (
                <label key={room.id} className="mt-2 flex items-center gap-2 text-sm">
                  <input
                    type="checkbox"
                    className="h-4 w-4 shrink-0"
                    checked={bridge.allowedRoomIds.includes(room.id)}
                    onChange={(event) => {
                      const checked = event.target.checked
                      setBridge((current) => current ? {
                        ...current,
                        allowedRoomIds: checked
                          ? [...current.allowedRoomIds, room.id]
                          : current.allowedRoomIds.filter((id) => id !== room.id),
                      } : current)
                    }}
                  />
                  {room.name}
                </label>
              ))}
              {bridge.allowedRoomIds.filter((id) => !visibleRooms.some((room) => room.id === id)).map((id) => (
                <label key={id} className="mt-2 flex items-center gap-2 text-sm">
                  <input
                    type="checkbox"
                    className="h-4 w-4 shrink-0"
                    checked
                    onChange={() => setBridge((current) => current ? {
                      ...current,
                      allowedRoomIds: current.allowedRoomIds.filter((roomId) => roomId !== id),
                    } : current)}
                  />
                  Unavailable room {id} (remove before saving)
                </label>
              ))}
            </fieldset>
          </div>
          <div className="mt-4 flex flex-wrap gap-2">
            <button
              type="button"
              onClick={() => void saveBridge()}
              aria-disabled={savingBridge || undefined}
              className="rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-60 aria-disabled:opacity-60"
            >
              {savingBridge ? 'Saving…' : 'Save bridge'}
            </button>
            <button type="button" onClick={() => void createPairingCode()} className="rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800">
              Create pairing code
            </button>
          </div>
          {pairingCode && (
            <p className="mt-3 rounded-md bg-amber-50 px-3 py-2 text-sm text-amber-900">
              Pairing code <strong>{pairingCode}</strong> expires at {pairingExpiresAt}. Send <strong>/pair {pairingCode}</strong> from Telegram. Once the chat replies, click Save bridge to load its ID into this form.
            </p>
          )}
          </>
        )}
      </section>
      <DevicesCard />
      <ManagedSettingsCard lockedKeys={lockedKeys} approvalFloor={approvalFloor} />
      {error && <p role="alert" className="mt-3 text-sm text-red-700">{error}</p>}
    </div>
  )
}
