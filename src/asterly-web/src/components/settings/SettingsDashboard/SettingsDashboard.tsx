import { useState, type KeyboardEvent } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import {
  Activity,
  ArrowRight,
  Bot,
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  Download,
  Hash,
  Plug,
  Server,
  Sparkles,
  Upload,
  type LucideIcon,
} from 'lucide-react'

export interface SettingsDashboardStats {
  bots: number
  rooms: number
  endpoints: number
  plugins: number
}

export type SettingsActivityType = 'bot' | 'room' | 'endpoint' | 'plugin' | 'settings' | (string & {})

export interface SettingsActivityItem {
  id: string
  action: string
  entity: string
  timestamp: string
  type: SettingsActivityType
}

export interface SettingsDashboardProps {
  stats: SettingsDashboardStats
  recentActivity: SettingsActivityItem[]
  onExport: () => void
  onImport: () => void
  isLoading: boolean
  isTransferring: boolean
}

type SettingsTabId = 'bots' | 'rooms' | 'endpoints' | 'plugins'

interface StatCardConfig {
  id: keyof SettingsDashboardStats
  label: string
  tab: SettingsTabId
  Icon: LucideIcon
}

interface WizardStepConfig {
  id: string
  title: string
  description: string
  buttonLabel: string
  tab: SettingsTabId
  statKey: keyof SettingsDashboardStats
  Icon: LucideIcon
}

const STAT_CARDS: readonly StatCardConfig[] = [
  { id: 'bots', label: 'Bots', tab: 'bots', Icon: Bot },
  { id: 'rooms', label: 'Rooms', tab: 'rooms', Icon: Hash },
  { id: 'endpoints', label: 'LLM Endpoints', tab: 'endpoints', Icon: Server },
  { id: 'plugins', label: 'Plugins & MCP', tab: 'plugins', Icon: Plug },
]

const QUICK_START_STEPS: readonly WizardStepConfig[] = [
  {
    id: 'add-endpoint',
    title: 'Add LLM Endpoint',
    description:
      'Connect an OpenAI-compatible, Azure OpenAI, Anthropic, Google Gemini, or local Ollama model provider.',
    buttonLabel: 'Add LLM Endpoint',
    tab: 'endpoints',
    statKey: 'endpoints',
    Icon: Server,
  },
  {
    id: 'create-bot',
    title: 'Create Bot',
    description:
      'Configure an AI participant with a role, system prompt, avatar, and model endpoint.',
    buttonLabel: 'Create Bot',
    tab: 'bots',
    statKey: 'bots',
    Icon: Bot,
  },
  {
    id: 'create-room',
    title: 'Create Room',
    description:
      'Create a workspace room and assign your bots to collaborate on conversations and tasks.',
    buttonLabel: 'Create Room',
    tab: 'rooms',
    statKey: 'rooms',
    Icon: Hash,
  },
]

const ACTIVITY_ICON_MAP: Record<string, LucideIcon> = {
  bot: Bot,
  room: Hash,
  endpoint: Server,
  plugin: Plug,
}

const MAX_RECENT_ACTIVITIES = 5

function formatActivityTimestamp(rawTimestamp: string): string {
  const parsed = Date.parse(rawTimestamp)
  if (Number.isNaN(parsed)) {
    return rawTimestamp
  }
  return new Intl.DateTimeFormat(undefined, {
    dateStyle: 'medium',
    timeStyle: 'short',
  }).format(new Date(parsed))
}

export function SettingsDashboard({
  stats,
  recentActivity,
  onExport,
  onImport,
  isLoading,
  isTransferring,
}: SettingsDashboardProps) {
  const navigate = useNavigate()
  const [currentStep, setCurrentStep] = useState(0)

  const isEmptyState =
    !isLoading &&
    stats.bots === 0 &&
    stats.rooms === 0 &&
    stats.endpoints === 0 &&
    stats.plugins === 0

  const activeStep = QUICK_START_STEPS[currentStep] ?? QUICK_START_STEPS[0]
  const visibleActivities = recentActivity.slice(0, MAX_RECENT_ACTIVITIES)

  function handleStepKeyDown(event: KeyboardEvent<HTMLButtonElement>, index: number) {
    const lastIndex = QUICK_START_STEPS.length - 1
    let nextIndex: number | null = null

    if (event.key === 'ArrowRight') {
      nextIndex = (index + 1) % QUICK_START_STEPS.length
    } else if (event.key === 'ArrowLeft') {
      nextIndex = (index - 1 + QUICK_START_STEPS.length) % QUICK_START_STEPS.length
    } else if (event.key === 'Home') {
      nextIndex = 0
    } else if (event.key === 'End') {
      nextIndex = lastIndex
    }

    if (nextIndex === null) return

    event.preventDefault()
    setCurrentStep(nextIndex)
    document.getElementById(`quick-start-step-${nextIndex}`)?.focus()
  }

  return (
    <div className="space-y-6" aria-busy={isLoading || isTransferring}>
      <section aria-labelledby="dashboard-stats-heading" className="space-y-3">
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <div>
            <h2
              id="dashboard-stats-heading"
              className="text-lg font-semibold text-[var(--maf-ink)]"
            >
              Settings Overview
            </h2>
            <p className="text-sm text-[var(--maf-ink-muted)]">
              Monitor configured resources and jump directly to each configuration area.
            </p>
          </div>
        </div>

        <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-4">
          {STAT_CARDS.map(({ id, label, tab, Icon }) => {
            const count = stats[id]
            return (
              <Link
                key={id}
                to={`?tab=${tab}`}
                aria-label={`${label}: ${isLoading ? 'loading' : count}. Open ${label} tab`}
                className="group flex min-h-[var(--maf-target)] flex-col justify-between gap-3 rounded-[var(--radius-xl)] border border-[var(--maf-line)] bg-[var(--maf-surface)] p-4 shadow-[var(--shadow-xs)] transition hover:border-indigo-300 hover:bg-[var(--maf-surface-raised)] focus-visible:outline-[var(--maf-focus)]"
              >
                <div className="flex items-center justify-between gap-3">
                  <span className="text-sm font-medium text-[var(--maf-ink-soft)]">{label}</span>
                  <span className="inline-flex h-9 w-9 shrink-0 items-center justify-center rounded-[var(--radius-lg)] bg-indigo-50 text-indigo-600">
                    <Icon className="h-4 w-4" aria-hidden="true" />
                  </span>
                </div>
                <div className="flex items-baseline justify-between gap-2">
                  {isLoading ? (
                    <span
                      className="inline-block h-7 w-12 animate-pulse rounded bg-slate-200"
                      aria-hidden="true"
                    />
                  ) : (
                    <span className="text-2xl font-semibold tabular-nums text-[var(--maf-ink)]">
                      {count}
                    </span>
                  )}
                  <span className="inline-flex items-center gap-1 text-xs font-medium text-indigo-600 group-hover:text-indigo-700">
                    Manage
                    <ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
                  </span>
                </div>
              </Link>
            )
          })}
        </div>
      </section>

      <section
        aria-labelledby="quick-start-heading"
        className={`rounded-[var(--radius-xl)] border bg-[var(--maf-surface)] p-5 shadow-[var(--shadow-xs)] ${
          isEmptyState
            ? 'border-indigo-500 ring-2 ring-indigo-500/20'
            : 'border-[var(--maf-line)]'
        }`}
      >
        <div className="flex flex-wrap items-start justify-between gap-3 border-b border-[var(--maf-line)] pb-4">
          <div className="space-y-1">
            <div className="flex flex-wrap items-center gap-2">
              <h2
                id="quick-start-heading"
                className="text-base font-semibold text-[var(--maf-ink)]"
              >
                Quick Start
              </h2>
              {isEmptyState ? (
                <span className="inline-flex items-center gap-1 rounded-[var(--radius-lg)] bg-indigo-600 px-2.5 py-0.5 text-xs font-medium text-[var(--maf-on-brand)]">
                  <Sparkles className="h-3.5 w-3.5" aria-hidden="true" />
                  Start here
                </span>
              ) : null}
            </div>
            <p className="text-sm text-[var(--maf-ink-muted)]">
              {isEmptyState
                ? 'No settings are configured yet. Follow these 3 steps to get your workspace ready.'
                : 'Follow these 3 steps to configure endpoints, bots, and chat rooms.'}
            </p>
          </div>

          <span
            aria-label={`Step ${currentStep + 1} of ${QUICK_START_STEPS.length}`}
            className="inline-flex shrink-0 items-center rounded-[var(--radius-lg)] border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-3 py-1 text-xs font-semibold tabular-nums text-[var(--maf-ink-soft)]"
          >
            {currentStep + 1}/{QUICK_START_STEPS.length}
          </span>
        </div>

        <ol
          aria-label="Quick Start steps"
          className="mt-4 grid grid-cols-1 gap-2 sm:grid-cols-3"
        >
          {QUICK_START_STEPS.map((step, index) => {
            const isActive = index === currentStep
            const isCompleted = !isLoading && stats[step.statKey] > 0

            return (
              <li key={step.id}>
                <button
                  id={`quick-start-step-${index}`}
                  type="button"
                  aria-current={isActive ? 'step' : undefined}
                  onClick={() => setCurrentStep(index)}
                  onKeyDown={(event) => handleStepKeyDown(event, index)}
                  className={`flex min-h-[var(--maf-target)] w-full items-center gap-2.5 rounded-[var(--radius-lg)] border px-3 py-2 text-left text-sm font-medium transition focus-visible:outline-[var(--maf-focus)] ${
                    isActive
                      ? 'border-indigo-600 bg-indigo-50 text-indigo-700'
                      : 'border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] text-[var(--maf-ink-soft)] hover:bg-[var(--maf-surface-raised)]'
                  }`}
                >
                  <span
                    className={`inline-flex h-6 w-6 shrink-0 items-center justify-center rounded-full text-xs font-semibold ${
                      isActive
                        ? 'bg-indigo-600 text-[var(--maf-on-brand)]'
                        : isCompleted
                          ? 'bg-emerald-100 text-emerald-700'
                          : 'bg-[var(--maf-surface)] text-[var(--maf-ink-muted)]'
                    }`}
                  >
                    {isCompleted && !isActive ? (
                      <CheckCircle2 className="h-3.5 w-3.5" aria-hidden="true" />
                    ) : (
                      index + 1
                    )}
                  </span>
                  <span className="truncate">{step.title}</span>
                </button>
              </li>
            )
          })}
        </ol>

        <div
          aria-live="polite"
          className="mt-4 rounded-[var(--radius-lg)] border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] p-4"
        >
          <div className="flex flex-wrap items-start justify-between gap-4">
            <div className="flex min-w-0 flex-1 items-start gap-3">
              <span className="inline-flex h-10 w-10 shrink-0 items-center justify-center rounded-[var(--radius-lg)] bg-indigo-50 text-indigo-600">
                <activeStep.Icon className="h-5 w-5" aria-hidden="true" />
              </span>
              <div className="min-w-0">
                <h3 className="text-base font-semibold text-[var(--maf-ink)]">
                  {activeStep.title}
                </h3>
                <p className="mt-1 text-sm text-[var(--maf-ink-soft)]">
                  {activeStep.description}
                </p>
              </div>
            </div>

            <button
              type="button"
              onClick={() => navigate(`?tab=${activeStep.tab}`)}
              className="inline-flex min-h-[var(--maf-target)] items-center gap-2 rounded-[var(--radius-lg)] bg-indigo-600 px-4 py-2 text-sm font-medium text-[var(--maf-on-brand)] shadow-[var(--shadow-xs)] transition hover:bg-indigo-700 focus-visible:outline-[var(--maf-focus)]"
            >
              {activeStep.buttonLabel}
              <ArrowRight className="h-4 w-4" aria-hidden="true" />
            </button>
          </div>

          <div className="mt-4 flex flex-wrap items-center justify-between gap-2 border-t border-[var(--maf-line)] pt-3">
            <button
              type="button"
              onClick={() => setCurrentStep((prev) => Math.max(0, prev - 1))}
              disabled={currentStep === 0}
              className="inline-flex min-h-[var(--maf-target)] items-center gap-1.5 rounded-[var(--radius-lg)] border border-[var(--maf-line)] bg-[var(--maf-surface)] px-3 py-1.5 text-xs font-medium text-[var(--maf-ink-soft)] transition hover:bg-[var(--maf-surface-raised)] focus-visible:outline-[var(--maf-focus)] disabled:opacity-50"
            >
              <ChevronLeft className="h-4 w-4" aria-hidden="true" />
              Previous
            </button>
            <button
              type="button"
              onClick={() =>
                setCurrentStep((prev) => Math.min(QUICK_START_STEPS.length - 1, prev + 1))
              }
              disabled={currentStep === QUICK_START_STEPS.length - 1}
              className="inline-flex min-h-[var(--maf-target)] items-center gap-1.5 rounded-[var(--radius-lg)] border border-[var(--maf-line)] bg-[var(--maf-surface)] px-3 py-1.5 text-xs font-medium text-[var(--maf-ink-soft)] transition hover:bg-[var(--maf-surface-raised)] focus-visible:outline-[var(--maf-focus)] disabled:opacity-50"
            >
              Next
              <ChevronRight className="h-4 w-4" aria-hidden="true" />
            </button>
          </div>
        </div>
      </section>

      <div className="grid grid-cols-1 gap-6 lg:grid-cols-3">
        <section
          aria-labelledby="recent-activity-heading"
          className="rounded-[var(--radius-xl)] border border-[var(--maf-line)] bg-[var(--maf-surface)] p-5 shadow-[var(--shadow-xs)] lg:col-span-2"
        >
          <div className="flex items-center justify-between gap-2 border-b border-[var(--maf-line)] pb-3">
            <h2
              id="recent-activity-heading"
              className="text-base font-semibold text-[var(--maf-ink)]"
            >
              Recent Activity
            </h2>
            <span className="text-xs text-[var(--maf-ink-muted)]">
              Last {MAX_RECENT_ACTIVITIES} updates
            </span>
          </div>

          {isLoading ? (
            <div role="status" className="py-8 text-center text-sm text-[var(--maf-ink-muted)]">
              Loading recent activity...
            </div>
          ) : visibleActivities.length === 0 ? (
            <div className="flex flex-col items-center justify-center py-8 text-center">
              <span className="mb-2 inline-flex h-10 w-10 items-center justify-center rounded-full bg-[var(--maf-surface-subtle)] text-[var(--maf-ink-muted)]">
                <Activity className="h-5 w-5" aria-hidden="true" />
              </span>
              <p className="text-sm font-medium text-[var(--maf-ink)]">No recent activity</p>
              <p className="mt-1 text-xs text-[var(--maf-ink-muted)]">
                Configuration changes to bots, rooms, endpoints, and plugins will appear here.
              </p>
            </div>
          ) : (
            <ul aria-label="Recent activity feed" className="divide-y divide-[var(--maf-line)]">
              {visibleActivities.map((item) => {
                const TypeIcon = ACTIVITY_ICON_MAP[item.type] ?? Activity
                return (
                  <li
                    key={item.id}
                    className="flex flex-wrap items-center justify-between gap-3 py-3 first:pt-4 last:pb-0"
                  >
                    <div className="flex min-w-0 items-center gap-3">
                      <span className="inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-[var(--radius-lg)] bg-[var(--maf-surface-subtle)] text-[var(--maf-ink-soft)]">
                        <TypeIcon className="h-4 w-4" aria-hidden="true" />
                      </span>
                      <div className="min-w-0">
                        <p className="text-sm text-[var(--maf-ink)]">
                          <span className="font-medium">{item.action}</span>{' '}
                          <span className="font-semibold">{item.entity}</span>
                        </p>
                      </div>
                    </div>
                    <time
                      dateTime={item.timestamp}
                      className="shrink-0 text-xs text-[var(--maf-ink-muted)]"
                    >
                      {formatActivityTimestamp(item.timestamp)}
                    </time>
                  </li>
                )
              })}
            </ul>
          )}
        </section>

        <section
          aria-labelledby="export-import-heading"
          className="flex flex-col justify-between rounded-[var(--radius-xl)] border border-[var(--maf-line)] bg-[var(--maf-surface)] p-5 shadow-[var(--shadow-xs)]"
        >
          <div>
            <h2
              id="export-import-heading"
              className="text-base font-semibold text-[var(--maf-ink)]"
            >
              Export &amp; Import
            </h2>
            <p className="mt-1 text-sm text-[var(--maf-ink-muted)]">
              Back up your configuration bundle to JSON or restore settings from an existing file.
            </p>
          </div>

          <div className="mt-5 flex flex-col gap-2.5">
            <button
              type="button"
              onClick={onExport}
              disabled={isLoading || isTransferring}
              className="inline-flex min-h-[var(--maf-target)] w-full items-center justify-center gap-2 rounded-[var(--radius-lg)] border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-4 py-2 text-sm font-medium text-[var(--maf-ink)] transition hover:bg-[var(--maf-surface-raised)] focus-visible:outline-[var(--maf-focus)] disabled:opacity-50"
            >
              <Download className="h-4 w-4" aria-hidden="true" />
              Export Settings
            </button>
            <button
              type="button"
              onClick={onImport}
              disabled={isLoading || isTransferring}
              className="inline-flex min-h-[var(--maf-target)] w-full items-center justify-center gap-2 rounded-[var(--radius-lg)] border border-[var(--maf-line)] bg-[var(--maf-surface-subtle)] px-4 py-2 text-sm font-medium text-[var(--maf-ink)] transition hover:bg-[var(--maf-surface-raised)] focus-visible:outline-[var(--maf-focus)] disabled:opacity-50"
            >
              <Upload className="h-4 w-4" aria-hidden="true" />
              Import Settings
            </button>
            {isTransferring ? (
              <p
                role="status"
                aria-live="polite"
                className="text-center text-xs text-[var(--maf-ink-muted)]"
              >
                Transferring settings...
              </p>
            ) : null}
          </div>
        </section>
      </div>
    </div>
  )
}

export default SettingsDashboard
