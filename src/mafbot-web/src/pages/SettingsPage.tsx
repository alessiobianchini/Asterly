import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { ArrowLeft, Bot, Hash, Plug, Server } from 'lucide-react'
import { fetchBots, fetchEndpoints, fetchPlugins, fetchRooms } from '../api/client'
import { BotsSettingsTab } from '../components/settings/BotsSettingsTab'
import { EndpointsSettingsTab } from '../components/settings/EndpointsSettingsTab'
import { PluginsSettingsTab } from '../components/settings/PluginsSettingsTab'
import { RoomsSettingsTab } from '../components/settings/RoomsSettingsTab'
import type { BotResponse, LlmEndpointResponse, PluginResponse, RoomResponse } from '../types/api'

type SettingsTab = 'bots' | 'rooms' | 'endpoints' | 'plugins'

export function SettingsPage() {
  const [activeTab, setActiveTab] = useState<SettingsTab>('bots')
  const [bots, setBots] = useState<BotResponse[]>([])
  const [rooms, setRooms] = useState<RoomResponse[]>([])
  const [endpoints, setEndpoints] = useState<LlmEndpointResponse[]>([])
  const [plugins, setPlugins] = useState<PluginResponse[]>([])
  const [isLoading, setIsLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false

    async function loadAll() {
      setIsLoading(true)
      setLoadError(null)
      try {
        const [loadedBots, loadedRooms, loadedEndpoints, loadedPlugins] = await Promise.all([
          fetchBots(),
          fetchRooms().catch(() => [] as RoomResponse[]),
          fetchEndpoints(),
          fetchPlugins(),
        ])
        if (!cancelled) {
          setBots(loadedBots)
          setRooms(loadedRooms)
          setEndpoints(loadedEndpoints)
          setPlugins(loadedPlugins)
        }
      } catch (err) {
        if (!cancelled) {
          setLoadError(err instanceof Error ? err.message : 'Failed to load settings.')
        }
      } finally {
        if (!cancelled) {
          setIsLoading(false)
        }
      }
    }

    void loadAll()
    return () => {
      cancelled = true
    }
  }, [])

  const tabs: { id: SettingsTab; label: string; Icon: typeof Bot }[] = [
    { id: 'bots', label: 'Bots', Icon: Bot },
    { id: 'rooms', label: 'Rooms', Icon: Hash },
    { id: 'endpoints', label: 'LLM Endpoints', Icon: Server },
    { id: 'plugins', label: 'Plugins & MCP', Icon: Plug },
  ]

  return (
    <div className="min-h-screen bg-slate-50 text-slate-900">
      <header className="border-b border-slate-200 bg-white">
        <div className="mx-auto flex max-w-5xl items-center justify-between px-6 py-4">
          <div className="flex items-center gap-4">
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
                Manage runtime bots, LLM endpoints, and plugins/MCP servers
              </p>
            </div>
          </div>
        </div>

        <div className="mx-auto max-w-5xl px-6">
          <nav role="tablist" aria-label="Settings sections" className="flex gap-1">
            {tabs.map(({ id, label, Icon }) => {
              const selected = activeTab === id
              return (
                <button
                  key={id}
                  type="button"
                  role="tab"
                  aria-selected={selected}
                  onClick={() => setActiveTab(id)}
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
      </header>

      <main className="mx-auto max-w-5xl px-6 py-6">
        {loadError && (
          <div
            role="alert"
            className="mb-6 rounded-lg border border-red-200 bg-red-50 px-4 py-3 text-sm text-red-700"
          >
            {loadError}
          </div>
        )}

        {isLoading ? (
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
      </main>
    </div>
  )
}
