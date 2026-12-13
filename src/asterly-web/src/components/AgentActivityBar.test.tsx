import { describe, expect, it } from 'vitest'
import { render, screen } from '@testing-library/react'
import { AgentActivityBar } from './AgentActivityBar'
import type { AgentActivity } from '../hooks/useRoomChat'

const activities: AgentActivity[] = [
  { botId: 'b1', botName: 'Dev', state: 'tool_running', currentToolName: 'terminal_exec' },
  { botId: 'b2', botName: 'Critic', state: 'thinking' },
]

describe('AgentActivityBar', () => {
  it('is not a live region, so per-bot tool changes never compete with the reply announcement', () => {
    render(<AgentActivityBar agentActivities={activities} />)

    const strip = screen.getByRole('group', { name: 'Active agents' })
    expect(strip).toHaveAttribute('aria-live', 'off')
    expect(strip).not.toHaveAttribute('role', 'status')
  })

  it('still shows each bot what it is doing', () => {
    render(<AgentActivityBar agentActivities={activities} />)

    expect(screen.getByText('Dev')).toBeInTheDocument()
    expect(screen.getByText('Running terminal_exec...')).toBeInTheDocument()
    expect(screen.getByText('Thinking...')).toBeInTheDocument()
  })

  it('falls back to the orchestrator text while no bot has started', () => {
    render(<AgentActivityBar agentActivities={[]} orchestratorStatus="Assigning work" />)

    expect(screen.getByText('Assigning work')).toBeInTheDocument()
  })
})
