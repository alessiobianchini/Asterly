import { useCallback, useEffect, useId, useRef, useState } from 'react'
import {
  createChatBridgePairingCode,
  fetchAppSettings,
  fetchChatBridgeSettings,
  fetchRooms,
  updateAppSettings,
  updateChatBridgeSettings,
} from '../../api/client'
import type { ChatBridgeSettings, RoomResponse } from '../../types/api'

export function SettingsGeneralTab() {
  const [keepAwake, setKeepAwake] = useState<boolean | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [rooms, setRooms] = useState<RoomResponse[]>([])
  const [bridge, setBridge] = useState<ChatBridgeSettings | null>(null)
  const [botToken, setBotToken] = useState('')
  const [allowedChats, setAllowedChats] = useState('')
  const [pairingCode, setPairingCode] = useState('')
  const [pairingExpiresAt, setPairingExpiresAt] = useState('')

  const statusId = useId()
  // Bumping the token invalidates responses that are still in flight, so a retry or an unmount can never
  // write stale values over newer ones.
  const loadToken = useRef(0)
  const load = useCallback(() => {
    const token = ++loadToken.current
    setError(null)
    Promise.all([fetchAppSettings(), fetchChatBridgeSettings(), fetchRooms()])
      .then(([appSettings, bridgeSettings, loadedRooms]) => {
        if (token !== loadToken.current) return
        setKeepAwake(appSettings.keepAwakeEnabled)
        setBridge(bridgeSettings)
        setAllowedChats(bridgeSettings.allowedChatIds.join(', '))
        setRooms(loadedRooms.filter((room) => !room.isDirect && !room.isArchived))
      })
      .catch((err: unknown) => {
        if (token !== loadToken.current) return
        setError(err instanceof Error ? err.message : 'Failed to load general settings.')
      })
  }, [])

  useEffect(() => {
    load()
    return () => { loadToken.current++ }
  }, [load])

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
    setError(null)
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
        allowedChatIds: ids,
        allowedRoomIds: bridge.allowedRoomIds,
      })
      setBridge(saved)
      setAllowedChats(saved.allowedChatIds.join(', '))
      setBotToken('')
    } catch {
      setError('Failed to save the Telegram bridge setting.')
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
        {keepAwake === null && !error && (
          <p id={statusId} role="status" className="mt-2 text-xs text-slate-500">
            Loading current value…
          </p>
        )}
        {keepAwake === null && error && (
          <p id={statusId} className="mt-2 text-xs text-slate-500">
            Current value unavailable.
          </p>
        )}
        {keepAwake === null && error && (
          <button
            type="button"
            onClick={() => load()}
            className="mt-3 rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800"
          >
            Retry
          </button>
        )}
      </section>

      {bridge && (
        <section className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
          <h2 className="text-lg font-semibold text-slate-900">Telegram bridge</h2>
          <p className="mt-1 text-sm text-slate-500">
            Outbound-only polling. The bridge has no public inbound endpoint and no shell or file commands.
          </p>
          <label className="mt-4 flex items-start gap-3 text-sm">
            <input
              type="checkbox"
              className="mt-0.5 h-4 w-4"
              checked={bridge.enabled}
              onChange={(event) => setBridge({ ...bridge, enabled: event.target.checked })}
            />
            <span className="font-medium text-slate-800">Enable Telegram bridge</span>
          </label>
          <label className="mt-3 flex items-start gap-3 text-sm">
            <input
              type="checkbox"
              className="mt-0.5 h-4 w-4"
              checked={bridge.writeEnabled}
              disabled={!bridge.enabled}
              onChange={(event) => setBridge({ ...bridge, writeEnabled: event.target.checked })}
            />
            <span>
              <span className="font-medium text-slate-800">Allow Telegram messages to start room runs</span>
              <span className="block text-slate-500">
                When enabled, an allowlisted chat can drive the bound room's bots with their configured tools, including under Turbo Mode. Leave this off for status, stop, and notifications only.
              </span>
            </span>
          </label>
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
            <label className="text-sm">
              <span className="block font-medium text-slate-800">Allowed chat IDs</span>
              <input
                value={allowedChats}
                onChange={(event) => setAllowedChats(event.target.value)}
                placeholder="123456789"
                className="mt-1 w-full rounded-md border border-slate-300 px-3 py-2"
              />
            </label>
            <label className="text-sm md:col-span-2">
              <span className="block font-medium text-slate-800">Bound room</span>
              <select
                value={bridge.boundRoomId ?? ''}
                onChange={(event) => setBridge({ ...bridge, boundRoomId: event.target.value || null })}
                className="mt-1 w-full rounded-md border border-slate-300 px-3 py-2"
              >
                <option value="">No room selected</option>
                {rooms.map((room) => <option key={room.id} value={room.id}>{room.name}</option>)}
              </select>
            </label>
            <fieldset className="text-sm md:col-span-2">
              <legend className="font-medium text-slate-800">Allowed rooms for /room</legend>
              <p className="mt-1 text-slate-500">Choose rooms that Telegram may switch to. The bound room is also allowed when the list is not empty. With no rooms selected, switching is disabled.</p>
              {rooms.length === 0 && <p className="mt-1 text-slate-500">No rooms available.</p>}
              {rooms.map((room) => (
                <label key={room.id} className="mt-2 flex items-center gap-2">
                  <input
                    type="checkbox"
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
              {bridge.allowedRoomIds.filter((id) => !rooms.some((room) => room.id === id)).map((id) => (
                <label key={id} className="mt-2 flex items-center gap-2">
                  <input
                    type="checkbox"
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
            <button type="button" onClick={() => void saveBridge()} className="rounded-md bg-slate-900 px-3 py-2 text-sm text-white">
              Save bridge
            </button>
            <button type="button" onClick={() => void createPairingCode()} className="rounded-md border border-slate-300 px-3 py-2 text-sm text-slate-800">
              Create pairing code
            </button>
          </div>
          {pairingCode && (
            <p className="mt-3 rounded-md bg-amber-50 px-3 py-2 text-sm text-amber-900">
              Pairing code <strong>{pairingCode}</strong> expires at {pairingExpiresAt}. Send <strong>/pair {pairingCode}</strong> from Telegram.
            </p>
          )}
        </section>
      )}
      {error && <p role="alert" className="mt-3 text-sm text-red-700">{error}</p>}
    </div>
  )
}
