import { useCallback, useEffect, useRef, useState, type ChangeEvent } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { Activity, ArrowLeft, ArrowLeftRight, Bot, BookOpen, Download, Hash, Plug, ScrollText, Search, Server, SlidersHorizontal, Stethoscope, Upload } from 'lucide-react'
import {
  exportSettingsBundle,
  fetchBots,
  fetchEndpoints,
  fetchPlugins,
  fetchRooms,
  importSettingsBundle,
  previewSettingsImport,
} from '../api/client'
import { BotsSettingsTab } from '../components/settings/BotsSettingsTab'
import { EndpointsSettingsTab } from '../components/settings/EndpointsSettingsTab'
import { PluginsSettingsTab } from '../components/settings/PluginsSettingsTab'
import { RoomsSettingsTab } from '../components/settings/RoomsSettingsTab'
import { AboutPanel } from '../components/settings/AboutPanel'
import { AuditSettingsTab } from '../components/settings/AuditSettingsTab'
import { ObservabilitySettingsTab } from '../components/settings/ObservabilitySettingsTab'
import { PluginUsageTable } from '../components/settings/PluginUsageTable'
import { SettingsGeneralTab } from '../components/settings/SettingsGeneralTab'
import { SkillsSettingsTab } from '../components/settings/SkillsSettingsTab'
import { SystemDoctorPanel } from '../components/settings/SystemDoctorPanel'
import { useDocumentTitle } from '../hooks/useDocumentTitle'
import type {
  BotResponse,
  LlmEndpointResponse,
  PluginResponse,
  RoomResponse,
  SettingsExportBundle,
  SettingsImportPreview,
} from '../types/api'

type SettingsTab = 'bots' | 'rooms' | 'endpoints' | 'plugins' | 'skills' | 'general' | 'diagnostics' | 'observability' | 'audit' | 'transfer'
const SETTINGS_TABS: readonly string[] = ['bots', 'rooms', 'endpoints', 'plugins', 'skills', 'general', 'diagnostics', 'observability', 'audit', 'transfer']

export function SettingsPage() {
  const location = useLocation()
  const searchParams = new URLSearchParams(location.search)
  const requestedTab = searchParams.get('tab')
  const [activeTab, setActiveTab] = useState<SettingsTab>(
    SETTINGS_TABS.includes(requestedTab ?? '') ? requestedTab as SettingsTab : 'bots',
  )
  const [pendingEditRoomId, setPendingEditRoomId] = useState<string | null>(
    () => requestedTab === 'rooms' ? searchParams.get('editRoomId') : null,
  )
  const [bots, setBots] = useState<BotResponse[]>([])
  const [rooms, setRooms] = useState<RoomResponse[]>([])
  const [endpoints, setEndpoints] = useState<LlmEndpointResponse[]>([])
  const [plugins, setPlugins] = useState<PluginResponse[]>([])
  const [isLoading, setIsLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [transferNotice, setTransferNotice] = useState<string | null>(null)
  const [includeSecrets, setIncludeSecrets] = useState(false)
  const [importMode, setImportMode] = useState<'merge' | 'replace'>('merge')
  const [isTransferring, setIsTransferring] = useState(false)
  const [pendingImport, setPendingImport] = useState<{ bundle: SettingsExportBundle; mode: 'merge' | 'replace'; fileName: string; preview: SettingsImportPreview } | null>(null)
  const [query, setQuery] = useState('')
  const fileInputRef = useRef<HTMLInputElement | null>(null)
  const searchRef = useRef<HTMLInputElement | null>(null)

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

  // Step 1: read the file and ask the server what it would change. Nothing is written until the user confirms.
  async function handleImportFileChange(e: ChangeEvent<HTMLInputElement>) {
    const file = e.target.files?.[0]
    e.target.value = ''
    if (!file) return

    setLoadError(null)
    setTransferNotice(null)
    setPendingImport(null)
    setIsTransferring(true)
    try {
      const raw = await file.text()
      const bundle = JSON.parse(raw) as SettingsExportBundle
      const preview = await previewSettingsImport(bundle, importMode)
      setPendingImport({ bundle, mode: importMode, fileName: file.name, preview })
    } catch (err) {
      setLoadError(err instanceof SyntaxError ? 'The selected file is not valid JSON.' : err instanceof Error ? err.message : 'Failed to read the settings file.')
    } finally {
      setIsTransferring(false)
    }
  }

  // Step 2: apply the previewed bundle.
  async function handleConfirmImport() {
    if (!pendingImport) return
    const { bundle, mode } = pendingImport
    setLoadError(null)
    setTransferNotice(null)
    setIsTransferring(true)
    try {
      const result = await importSettingsBundle(bundle, mode)
      setPendingImport(null)
      await loadAll()
      setTransferNotice(
        `Imported ${result.endpointsImported} endpoints, ${result.pluginsImported} plugins, ${result.botsImported} bots, ${result.roomsImported} rooms (${mode}).`,
      )
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : 'Failed to import settings.')
    } finally {
      setIsTransferring(false)
    }
  }

  const tabs: { id: SettingsTab; label: string; Icon: typeof Bot; keywords: string; items: string[] }[] = [
    { id: 'bots', label: 'Bots', Icon: Bot, keywords: 'agents prompts skills avatar approval model', items: bots.map((b) => b.name) },
    { id: 'rooms', label: 'Rooms', Icon: Hash, keywords: 'chat rooms turns turbo members', items: rooms.map((r) => r.name) },
    { id: 'endpoints', label: 'LLM Endpoints', Icon: Server, keywords: 'models providers api keys openai azure anthropic gemini ollama', items: endpoints.map((e) => e.name) },
    { id: 'plugins', label: 'Plugins & MCP', Icon: Plug, keywords: 'mcp servers tools native', items: plugins.map((p) => p.name) },
    { id: 'skills', label: 'Skills', Icon: BookOpen, keywords: 'skill.md agent skills folder instructions skill_load', items: [] },
    { id: 'general', label: 'General', Icon: SlidersHorizontal, keywords: 'keep awake sleep power startup updates version', items: [] },
    { id: 'diagnostics', label: 'Diagnostics', Icon: Stethoscope, keywords: 'about version licence support doctor health check database keyring endpoints plugins workspaces troubleshoot', items: [] },
    { id: 'observability', label: 'Observability', Icon: Activity, keywords: 'metrics traces logs requests tokens tool calls errors grafana dashboard monitoring', items: [] },
    { id: 'audit', label: 'Audit', Icon: ScrollText, keywords: 'audit log trail compliance export csv json actor approvals tool calls', items: [] },
    { id: 'transfer', label: 'Import & Export', Icon: ArrowLeftRight, keywords: 'backup restore bundle json secrets transfer', items: [] },
  ]
  const needle = query.trim().toLowerCase()
  const visibleTabs = tabs
    .map((tab) => ({
      ...tab,
      count: needle ? tab.items.filter((name) => name.toLowerCase().includes(needle)).length : tab.items.length,
      matchesSection: `${tab.label} ${tab.keywords}`.toLowerCase().includes(needle),
    }))
    .filter((tab) => !needle || tab.matchesSection || tab.count > 0)
  useEffect(() => {
    // On a narrow screen the tab strip scrolls sideways: keep the selected tab visible.
    document.getElementById(`settings-tab-${activeTab}`)?.scrollIntoView?.({ inline: 'nearest', block: 'nearest' })
  }, [activeTab, isLoading])

  useDocumentTitle(`Settings – ${tabs.find((tab) => tab.id === activeTab)?.label ?? 'Settings'}`)

  const focusableTab = visibleTabs.some((tab) => tab.id === activeTab) ? activeTab : visibleTabs[0]?.id

  function selectTab(id: SettingsTab, focus = false) {
    setActiveTab(id)
    if (id !== 'rooms') setPendingEditRoomId(null)
    if (focus) document.getElementById(`settings-tab-${id}`)?.focus()
  }

  useEffect(() => {
    function onKeyDown(event: KeyboardEvent) {
      const target = event.target as HTMLElement
      if (event.key !== '/' || target.closest('input, textarea, select, [contenteditable="true"]')) return
      event.preventDefault()
      searchRef.current?.focus()
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [])

  return (
    <div className="min-h-screen bg-slate-50 text-slate-900">
      <a href="#settings-content" className="maf-skip-link">Skip to settings</a>
      <header className="border-b border-slate-200 bg-white">
        <div className="mx-auto flex max-w-6xl flex-wrap items-center gap-4 px-4 py-4 sm:px-6">
          <Link
            to="/"
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50"
          >
            <ArrowLeft className="h-4 w-4" />
            Back to Chat
          </Link>
          <div className="min-w-0">
            <h1 className="text-xl font-semibold text-slate-900">Settings</h1>
            <p className="text-xs text-slate-500">
              Manage runtime bots, rooms, LLM endpoints, and plugins/MCP servers
            </p>
          </div>
        </div>
      </header>

      <div className="mx-auto flex max-w-6xl flex-col gap-6 px-4 py-6 sm:px-6 md:flex-row md:items-start">
        <aside className="min-w-0 md:sticky md:top-6 md:w-60 md:shrink-0">
          <div className="relative">
            <Search aria-hidden="true" className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-slate-500" />
            <input
              ref={searchRef}
              type="search"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              onKeyDown={(e) => {
                if ((e.key === 'Enter' || e.key === 'ArrowDown') && visibleTabs[0]) {
                  e.preventDefault()
                  selectTab(e.key === 'Enter' ? visibleTabs[0].id : focusableTab ?? visibleTabs[0].id, true)
                } else if (e.key === 'Escape' && query) {
                  e.preventDefault()
                  setQuery('')
                }
              }}
              aria-label="Search settings"
              aria-keyshortcuts="/"
              aria-controls="settings-sections"
              placeholder="Search settings"
              className="w-full rounded-lg border border-slate-300 bg-white py-2 pl-9 pr-3 text-sm text-slate-900 placeholder:text-slate-500"
            />
          </div>
          {needle && visibleTabs.length === 0 && (
            <p role="status" className="mt-3 px-1 text-sm text-slate-600">No settings match “{query.trim()}”.</p>
          )}
          <nav aria-label="Settings categories" className="mt-3">
            <div
              id="settings-sections"
              role="tablist"
              aria-label="Settings sections"
              aria-orientation="vertical"
              className="flex gap-1 overflow-x-auto pb-1 md:flex-col md:overflow-visible md:pb-0"
            >
              {visibleTabs.map(({ id, label, Icon, count, items }, index) => {
                const selected = activeTab === id
                return (
                  <button
                    key={id}
                    type="button"
                    role="tab"
                    id={`settings-tab-${id}`}
                    aria-controls="settings-content"
                    aria-selected={selected}
                    aria-describedby={items.length || needle ? `settings-tab-${id}-count` : undefined}
                    tabIndex={id === focusableTab ? 0 : -1}
                    onClick={() => selectTab(id)}
                    onKeyDown={(event) => {
                      const last = visibleTabs.length - 1
                      const nextIndex = event.key === 'ArrowDown' || event.key === 'ArrowRight' ? (index === last ? 0 : index + 1)
                        : event.key === 'ArrowUp' || event.key === 'ArrowLeft' ? (index === 0 ? last : index - 1)
                          : event.key === 'Home' ? 0
                            : event.key === 'End' ? last : null
                      if (nextIndex === null) return
                      event.preventDefault()
                      selectTab(visibleTabs[nextIndex].id, true)
                    }}
                    className={`flex shrink-0 items-center gap-2.5 rounded-lg px-3 py-2 text-left text-sm font-medium transition md:w-full ${
                      selected
                        ? 'bg-indigo-50 text-indigo-700'
                        : 'text-slate-700 hover:bg-slate-100 hover:text-slate-900'
                    }`}
                  >
                    <Icon aria-hidden="true" className="h-4 w-4 shrink-0" />
                    <span className="flex-1 whitespace-nowrap">{label}</span>
                    {(items.length > 0 || needle) && (
                      <span
                        id={`settings-tab-${id}-count`}
                        aria-hidden="true"
                        className="rounded-full bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-600"
                      >
                        {needle ? `${count} match${count === 1 ? '' : 'es'}` : count}
                      </span>
                    )}
                  </button>
                )
              })}
            </div>
          </nav>
        </aside>

        <main className="min-w-0 flex-1">
          <div id="settings-content" role="tabpanel" aria-labelledby={`settings-tab-${activeTab}`} tabIndex={0}>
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
                    initialEditRoomId={pendingEditRoomId}
                  />
                )}
                {activeTab === 'endpoints' && (
                  <EndpointsSettingsTab
                    endpoints={endpoints}
                    onEndpointsChange={setEndpoints}
                    bots={bots}
                    onBotsChange={setBots}
                  />
                )}
                {activeTab === 'plugins' && (
                  <PluginsSettingsTab
                    plugins={plugins}
                    bots={bots}
                    onPluginsChange={setPlugins}
                  />
                )}
                {activeTab === 'general' && <SettingsGeneralTab />}
                {activeTab === 'diagnostics' && (
                  <>
                    <AboutPanel />
                    <SystemDoctorPanel />
                  </>
                )}
                {activeTab === 'observability' && <ObservabilitySettingsTab />}
                {activeTab === 'skills' && <SkillsSettingsTab />}
                {activeTab === 'audit' && (
                  <div className="space-y-4">
                    <PluginUsageTable plugins={plugins} />
                    <AuditSettingsTab />
                  </div>
                )}
                {activeTab === 'transfer' && (
                  <section aria-labelledby="settings-transfer-heading" className="space-y-4">
                    <div>
                      <h2 id="settings-transfer-heading" className="text-lg font-semibold text-slate-900">Import &amp; Export</h2>
                      <p className="text-sm text-slate-500">
                        Back up or restore bots, rooms, LLM endpoints, and plugins as a JSON bundle.
                      </p>
                    </div>
                    <div className="divide-y divide-slate-200 rounded-xl border border-slate-200 bg-white">
                      <div className="flex flex-wrap items-center justify-between gap-4 p-4">
                        <div className="min-w-0">
                          <h3 className="text-sm font-semibold text-slate-900">Export</h3>
                          <p className="text-sm text-slate-500">Secrets are redacted unless you include them.</p>
                          <label className="mt-2 inline-flex items-center gap-2 text-sm text-slate-700">
                            <input
                              type="checkbox"
                              checked={includeSecrets}
                              onChange={(e) => setIncludeSecrets(e.target.checked)}
                            />
                            Include secrets
                          </label>
                        </div>
                        <button
                          type="button"
                          onClick={() => void handleExportSettings()}
                          disabled={isTransferring}
                          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
                        >
                          <Download aria-hidden="true" className="h-4 w-4" />
                          Export Settings
                        </button>
                      </div>
                      <div className="flex flex-wrap items-center justify-between gap-4 p-4">
                        <div className="min-w-0">
                          <h3 className="text-sm font-semibold text-slate-900">Import</h3>
                          <p className="text-sm text-slate-500">Merge adds or updates entries; Replace overwrites everything.</p>
                          <select
                            aria-label="Import mode"
                            value={importMode}
                            onChange={(e) => setImportMode(e.target.value as 'merge' | 'replace')}
                            className="mt-2 rounded-lg border border-slate-300 bg-white px-2 py-1.5 text-sm text-slate-700"
                          >
                            <option value="merge">Merge</option>
                            <option value="replace">Replace</option>
                          </select>
                        </div>
                        <button
                          type="button"
                          onClick={() => fileInputRef.current?.click()}
                          disabled={isTransferring}
                          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-200 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
                        >
                          <Upload aria-hidden="true" className="h-4 w-4" />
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
                      {pendingImport && (
                        <section aria-label="Import preview" className="border-t border-slate-200 bg-slate-50 p-4">
                          <h3 className="text-sm font-semibold text-slate-900">
                            Review before importing {pendingImport.fileName} ({pendingImport.mode})
                          </h3>
                          <table className="mt-2 w-full max-w-md text-left text-sm text-slate-700">
                            <thead>
                              <tr className="text-xs uppercase text-slate-500">
                                <th scope="col" className="py-1 pr-4 font-medium">Section</th>
                                <th scope="col" className="py-1 pr-4 font-medium">Create</th>
                                <th scope="col" className="py-1 pr-4 font-medium">Update</th>
                                <th scope="col" className="py-1 font-medium">Remove</th>
                              </tr>
                            </thead>
                            <tbody>
                              {([
                                ['Endpoints', pendingImport.preview.endpoints],
                                ['Plugins', pendingImport.preview.plugins],
                                ['Bots', pendingImport.preview.bots],
                                ['Rooms', pendingImport.preview.rooms],
                              ] as const).map(([label, change]) => (
                                <tr key={label}>
                                  <th scope="row" className="py-1 pr-4 font-medium">{label}</th>
                                  <td className="py-1 pr-4">{change.create}</td>
                                  <td className="py-1 pr-4">{change.update}</td>
                                  <td className="py-1">{change.remove}</td>
                                </tr>
                              ))}
                            </tbody>
                          </table>
                          {(pendingImport.preview.credentialsMissing?.length ?? 0) > 0 && (
                            <div className="mt-2 rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-sm text-amber-900">
                              <p>This bundle has no secrets for the items below: re-enter them after the import, or those items will fail to connect.</p>
                              <ul aria-label="Credentials that will be missing" className="mt-1 list-disc pl-5">
                                {pendingImport.preview.credentialsMissing!.map((item) => (
                                  <li key={item}>{item}</li>
                                ))}
                              </ul>
                            </div>
                          )}
                          {pendingImport.mode === 'replace' && (
                            <p role="alert" className="mt-2 text-sm text-red-700">
                              Replace mode deletes all existing bots, rooms, endpoints and plugins first, including their message history.
                            </p>
                          )}
                          <div className="mt-3 flex gap-2">
                            <button
                              type="button"
                              disabled={isTransferring}
                              onClick={() => void handleConfirmImport()}
                              className="rounded-lg bg-indigo-600 px-3 py-1.5 text-sm font-medium text-white hover:bg-indigo-700 disabled:opacity-50"
                            >
                              Apply import
                            </button>
                            <button
                              type="button"
                              disabled={isTransferring}
                              onClick={() => setPendingImport(null)}
                              className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm font-medium text-slate-700 hover:bg-slate-50 disabled:opacity-50"
                            >
                              Cancel
                            </button>
                          </div>
                        </section>
                      )}
                    </div>
                  </section>
                )}
              </>
            )}
          </div>
        </main>
      </div>
    </div>
  )
}
