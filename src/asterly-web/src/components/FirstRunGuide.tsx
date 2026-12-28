import { useEffect, useState } from 'react'
import { Link } from 'react-router-dom'
import { Check, Circle } from 'lucide-react'
import { fetchEndpoints } from '../api/client'
import type { LlmEndpointResponse } from '../types/api'

// The seeded default endpoint (DbSeeder) has no key and points at a placeholder address, so it cannot answer yet.
const SEEDED_NAME = 'freellmapi'
const SEEDED_BASE_URL = 'http://localhost:8000/v1'

function isConfigured(endpoint: LlmEndpointResponse): boolean {
  if (endpoint.secretUnreadable) return false
  if (endpoint.hasApiKey) return true
  // A keyless endpoint is valid for local servers, but not the untouched seeded placeholder.
  return !(endpoint.name === SEEDED_NAME && endpoint.baseUrl === SEEDED_BASE_URL)
}

interface FirstRunGuideProps {
  botCount: number
  roomCount: number
}

/**
 * Setup checklist for an empty chat. Shows only while the LLM endpoint, a bot or a room is missing, and renders
 * nothing while loading or when the endpoint lookup fails, so it never claims a problem it could not verify.
 */
export function FirstRunGuide({ botCount, roomCount }: FirstRunGuideProps) {
  const [endpointDone, setEndpointDone] = useState<boolean | null>(null)

  useEffect(() => {
    let cancelled = false
    fetchEndpoints()
      .then((endpoints) => {
        if (!cancelled) setEndpointDone(endpoints.some(isConfigured))
      })
      .catch(() => {
        if (!cancelled) setEndpointDone(null)
      })
    return () => {
      cancelled = true
    }
  }, [])

  if (endpointDone === null) return null

  const steps = [
    { label: 'Add an LLM endpoint', done: endpointDone, to: '/settings?tab=endpoints' },
    { label: 'Create a bot', done: botCount > 0, to: '/settings?tab=bots' },
    { label: 'Create a room', done: roomCount > 0, to: '/settings?tab=rooms' },
    { label: 'Send a message in the box below', done: false, to: null },
  ]
  if (steps.slice(0, 3).every((step) => step.done)) return null

  return (
    <section
      aria-labelledby="first-run-heading"
      className="w-full max-w-xl rounded-xl border border-slate-200 bg-white p-4 text-left"
    >
      <h2 id="first-run-heading" className="text-sm font-semibold text-slate-900">
        Set up Asterly
      </h2>
      <p className="mt-1 text-xs text-slate-600">
        Bots cannot answer until an LLM endpoint is ready. Work through these steps.
      </p>
      <ol aria-label="Setup steps" className="mt-3 space-y-2">
        {steps.map((step) => (
          <li key={step.label} className="flex flex-wrap items-center gap-x-2 gap-y-1 text-sm">
            {step.done ? (
              <Check className="h-4 w-4 shrink-0 text-emerald-600" aria-hidden="true" />
            ) : (
              <Circle className="h-4 w-4 shrink-0 text-slate-400" aria-hidden="true" />
            )}
            <span className="font-medium text-slate-800">{step.label}</span>
            <span className={`text-xs font-medium ${step.done ? 'text-emerald-700' : 'text-slate-500'}`}>
              {step.done ? 'Done' : 'To do'}
            </span>
            {step.to ? (
              <Link
                to={step.to}
                className="ml-auto text-xs font-medium text-indigo-600 underline-offset-2 hover:underline focus-visible:outline-2 focus-visible:outline-indigo-600"
              >
                {step.done ? 'Review' : 'Open'}
                <span className="sr-only"> {step.label.toLowerCase()} settings</span>
              </Link>
            ) : null}
          </li>
        ))}
      </ol>
    </section>
  )
}
