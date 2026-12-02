import { useCallback, useEffect, useRef, useState, type ChangeEvent } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { ArrowLeft, Bot, Download, Hash, Plug, Server, Upload } from 'lucide-react'
import {
  exportSettingsBundle,
  fetchBots,
  fetchEndpoints,
  fetchPlugins,
  fetchRooms,
  importSettingsBundle,
} from '../api/client'
import { BotsSettingsTab } from '../components/settings/BotsSettingsTab'
import { EndpointsSettingsTab } from '../components/settings/EndpointsSettingsTab'
import { PluginsSettingsTab } from '../components/settings/PluginsSettingsTab'
import { RoomsSettingsTab } from '../components/settings/RoomsSettingsTab'
import {
  SettingsDashboard,
  type SettingsActivityItem,
  type SettingsDashboardStats,
} from '../components/settings/SettingsDashboard/SettingsDashboard'
import type {
  BotResponse,
  LlmEndpointResponse,
  PluginResponse,
  RoomResponse,
  SettingsExportBundle,
} from '../types/api'

type SettingsTab = 'bots' | 'rooms' | 'endpoints' | 'plugins'

export function SettingsPage() {
  const location = useLocation()
  const searchParams = new URLSearchParams(location.search)
  const requestedTab = searchParams.get('tab')
  const [activeTab, setActiveTab] = useState<SettingsTab>(
    requestedTab === 'rooms' || requestedTab === 'endpoints' || requestedTab === 'plugins'
      ? requestedTab
      : 'bots',
  )
  const [pendingEditRoomId, setPendingEditRoomId] = useState<string | null>(
    () => requestedTab === 'rooms' ? searchParams.get('editRoomId') : null,
  )
  const [bots, setBots] = useState<BotResponse[]>([])
  const [rooms, setRooms] = useState<RoomResponse[]>([])
  const [endpoints, setEndpoints] = useState<LlmEndpointResponse[]>([])
  const [plugins, setPlugins] = useState<PluginResponse[]>([])
  const [recentActivity] = useState<SettingsActivityItem[]>([])
  useEffect(() => {
    setActiveTab(
      requestedTab === 'rooms' || requestedTab === 'endpoints' || requestedTab === 'plugins'
        ? requestedTab
        : 'bots',
    )
  }, [requestedTab])
  const [isLoading, setIsLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [transferNotice, setTransferNotice] = useState<string | null>(null)
  const [includeSecrets, setIncludeSecrets] = useState(false)
  const [importMode, setImportMode] = useState<'merge' | 'replace'>('merge')
  const [isTransferring, setIsTransferring] = useState(false)
  const fileInputRef = useRef<HTMLInputElement | null>(null)

  const loadAll = useCallback(async (isCancelled?: () => boolean) => {
    setIsLoading(true)
    setLoadError(null)
    try {
      const [loadedBots, loadedRooms, loadedEndpoints, loadedPlugins] = await Promise.all([
        fetchBots(),
        fetchRooms(),
        fetchEndpoints(),
        fetchPlugins(),
      ])
      if (!isCancelled?.()) {
        setBots(loadedBots)
        setRooms(loadedRooms)
        setEndpoints(loadedEndpoints)
        setPlugins(loadedPlugins)
      }
    } catch (err) {
      if (!isCancelled?.()) {
        setLoadError(err instanceof Error ? err.message : 'Failed to load settings.')
      }
    } finally {
      if (!isCancelled?.()) {
        setIsLoading(false)
      }
    }
  }, [])

  useEffect(() => {
    let cancelled = false
    Promise.resolve().then(() => {
      if (!cancelled) {
        void loadAll(() => cancelled)
      }
    })
    return () => {
      cancelled = true
    }
  }, [loadAll])

  async function handleExportSettings() {
    setLoadError(null)
    setTransferNotice(null)
    setIsTransferring(true)
    try {
      const bundle = await exportSettingsBundle(includeSecrets)
      const json = JSON.stringify(bundle, null, 2)
      const blob = new Blob([json], { type: 'application/json;charset=utf-8' })
      const url = URL.createObjectURL(blob)
      const a = document.createElement('a')
      const dateStr = new Date().toISOString().slice(0, 10)
      a.href = url
      a.download = `asterly-settings-${dateStr}.json`
      a.click()
      URL.revokeObjectURL(url)
      setTransferNotice(
        includeSecrets
          ? 'Exported full settings bundle (including API keys & secrets).'
          : 'Exported settings bundle (secrets redacted).',
      )
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : 'Failed to export settings.')
    } finally {
      setIsTransferring(false)
    }
  }

  async function handleImportFileChange(e: ChangeEvent<HTMLInputElement>) {
    const file = e.target.files?.[0]
    e.target.value = ''
    if (!file) return

    if (
      importMode === 'replace' &&
      !window.confirm('Replace mode will overwrite all existing bots, rooms, endpoints, and plugins. Continue?')
    ) {
      return
    }

    setLoadError(null)
    setTransferNotice(null)
    setIsTransferring(true)
    try {
      const raw = await file.text()
      const parsed = JSON.parse(raw) as SettingsExportBundle
      const result = await importSettingsBundle(parsed, importMode)
      await loadAll()
      setTransferNotice(
        `Imported ${result.endpointsImported} endpoints, ${result.pluginsImported} plugins, ${result.botsImported} bots, ${result.roomsImported} rooms (${importMode}).`,
      )
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : 'Failed to import settings.')
    } finally {
      setIsTransferring(false)
    }
  }

  const tabs: { id: SettingsTab; label: string; Icon: typeof Bot }[] = [
    { id: 'bots', label: 'Bots', Icon: Bot },
    { id: 'rooms', label: 'Rooms', Icon: Hash },
    { id: 'endpoints', label: 'LLM Endpoints', Icon: Server },
    { id: 'plugins', label: 'Plugins & MCP', Icon: Plug },
  ]

  const dashboardStats: SettingsDashboardStats = {
    bots: bots.length,
    rooms: rooms.length,
    endpoints: endpoints.length,
    plugins: plugins.length,
  }

  return (
    <div className="min-h-screen bg-slate-50 text-slate-900">
      <a href="#settings-content" className="maf-skip-link">Skip to settings</a>
      <header className="border-b border-slate-200 bg-white">
        <div className="mx-auto flex max-w-5xl flex-wrap items-center justify-between gap-4 px-6 py-4">
          <div className="flex min-w-0 flex-wrap items-center gap-4">
            <Link
              to="/"
              className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50"
            >
              <ArrowLeft className="h-4 w-4" />
              Back to Chat
            </Link>
            <div>
              <h1 className="text-xl font-semibold text-slate-900">Settings</h1>
              <p className="text-xs text-slate-500">
                Manage runtime bots, rooms, LLM endpoints, and plugins/MCP servers
              </p>
            </div>
          </div>

          <div className="flex flex-wrap items-center gap-2">
            <label className="inline-flex items-center gap-1.5 text-xs text-slate-600">
              <input
                type="checkbox"
                checked={includeSecrets}
                onChange={(e) => setIncludeSecrets(e.target.checked)}
              />
              Include secrets
            </label>
            <button
              type="button"
              onClick={() => void handleExportSettings()}
              disabled={isLoading || isTransferring}
              className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
            >
              <Download className="h-3.5 w-3.5" />
              Export Settings
            </button>
            <select
              aria-label="Import mode"
              value={importMode}
              onChange={(e) => setImportMode(e.target.value as 'merge' | 'replace')}
              className="rounded-lg border border-slate-200 bg-white px-2 py-1.5 text-xs text-slate-700"
            >
              <option value="merge">Merge</option>
              <option value="replace">Replace</option>
            </select>
            <button
              type="button"
              onClick={() => fileInputRef.current?.click()}
              disabled={isLoading || isTransferring}
              className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-xs font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
            >
              <Upload className="h-3.5 w-3.5" />
              Import Settings
            </button>
            <input
              ref={fileInputRef}
              type="file"
              accept=".json,application/json"
              aria-label="Import settings file"
              className="hidden"
              onChange={(e) => void handleImportFileChange(e)}
            />
          </div>
        </div>

        {requestedTab ? (
          <div className="mx-auto max-w-5xl px-6">
            <nav role="tablist" aria-label="Settings sections" className="flex flex-wrap gap-1">
              {tabs.map(({ id, label, Icon }) => {
                const selected = activeTab === id
                return (
                  <button
                    key={id}
                    type="button"
                    role="tab"
                    id={`settings-tab-${id}`}
                    aria-controls="settings-content"
                    aria-selected={selected}
                    tabIndex={selected ? 0 : -1}
                    onClick={() => {
                      setActiveTab(id)
                      if (id !== 'rooms') setPendingEditRoomId(null)
                    }}
                    onKeyDown={(event) => {
                      const index = tabs.findIndex((tab) => tab.id === id)
                      const nextIndex = event.key === 'ArrowRight' ? (index + 1) % tabs.length
                        : event.key === 'ArrowLeft' ? (index - 1 + tabs.length) % tabs.length
                          : event.key === 'Home' ? 0
                            : event.key === 'End' ? tabs.length - 1 : null
                      if (nextIndex === null) return
                      event.preventDefault()
                      const nextTab = tabs[nextIndex].id
                      setActiveTab(nextTab)
                      document.getElementById(`settings-tab-${nextTab}`)?.focus()
                    }}
                    className={`inline-flex items-center gap-2 border-b-2 px-4 py-2.5 text-sm font-medium transition ${
                      selected
                        ? 'border-indigo-600 text-indigo-600'
                        : 'border-transparent text-slate-600 hover:text-slate-900'
                    }`}
                  >
                    <Icon className="h-4 w-4" />
                    {label}
                  </button>
                )
              })}
            </nav>
          </div>
        ) : null}
      </header>

      <main className="mx-auto max-w-5xl px-4 py-6 sm:px-6">
        <div
          id="settings-content"
          role={requestedTab ? 'tabpanel' : undefined}
          aria-labelledby={requestedTab ? `settings-tab-${activeTab}` : undefined}
          tabIndex={requestedTab ? 0 : undefined}
        >
          {transferNotice && (
            <div
              role="status"
              className="mb-4 rounded-lg border border-emerald-200 bg-emerald-50 px-4 py-3 text-sm text-emerald-800"
            >
              {transferNotice}
            </div>
          )}
          {loadError && (
            <div
              role="alert"
              className="mb-6 rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700"
            >
              {loadError}
            </div>
          )}

          {!requestedTab ? (
            <SettingsDashboard
              stats={dashboardStats}
              recentActivity={recentActivity}
              onExport={handleExportSettings}
              onImport={() => fileInputRef.current?.click()}
              isLoading={isLoading}
              isTransferring={isTransferring}
            />
          ) : isLoading ? (
            <div className="rounded-xl border border-slate-200 bg-white p-8 text-center text-sm text-slate-500">
              Loading settings...
            </div>
          ) : (
            <>
              {activeTab === 'bots' && (
                <BotsSettingsTab
                  bots={bots}
                  endpoints={endpoints}
                  plugins={plugins}
                  onBotsChange={setBots}
                />
              )}
              {activeTab === 'rooms' && (
                <RoomsSettingsTab
                  rooms={rooms}
                  bots={bots}
                  plugins={plugins}
                  onRoomsChange={setRooms}
                  initialEditRoomId={pendingEditRoomId}
                />
              )}
              {activeTab === 'endpoints' && (
                <EndpointsSettingsTab
                  endpoints={endpoints}
                  onEndpointsChange={setEndpoints}
                />
              )}
              {activeTab === 'plugins' && (
                <PluginsSettingsTab
                  plugins={plugins}
                  onPluginsChange={setPlugins}
                />
              )}
            </>
          )}
        </div>
      </main>
    </div>
  )
}
