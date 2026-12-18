import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import { BotSkillsEditor } from './BotSkillsEditor'
import { fetchAgentSkills, fetchBotSkills } from '../../api/client'
import type { AgentSkillsResponse, BotSkillCatalog, BotSkillPreferences } from '../../types/api'

vi.mock('../../api/client', () => ({
  fetchAgentSkills: vi.fn(),
  fetchBotSkills: vi.fn(),
}))

afterEach(() => vi.clearAllMocks())

const botSkillCatalog: BotSkillCatalog = { skills: [], profiles: [], licenseNotice: '' }
const agentSkills: AgentSkillsResponse = {
  globalFolder: 'C:\\Users\\me\\AppData\\Local\\MAFBot\\skills',
  skills: [
    { name: 'pdf-tools', description: 'Work with PDFs.', source: 'global', path: 'C:\\skills\\pdf-tools', active: true, room: null, overriddenInRooms: [] },
  ],
  invalid: [],
}

describe('BotSkillsEditor', () => {
  it('assigns loaded skills to one bot and preserves its bundled skill overrides', async () => {
    vi.mocked(fetchAgentSkills).mockResolvedValue(agentSkills)
    vi.mocked(fetchBotSkills).mockResolvedValue(botSkillCatalog)
    const value: BotSkillPreferences = {
      skillProfile: 'general',
      defaultSkillsEnabled: true,
      skillOverridesJson: '{"test-driven-development":"Use our checklist."}',
    }
    const onChange = vi.fn()
    render(<BotSkillsEditor botName="Researcher" value={value} onChange={onChange} />)

    fireEvent.click(screen.getByRole('button', { name: 'Load Agent Skills' }))
    const assignment = await screen.findByRole('checkbox', { name: 'Assign pdf-tools to Researcher' })
    fireEvent.click(assignment)

    const saved = onChange.mock.lastCall?.[0] as BotSkillPreferences
    expect(JSON.parse(saved.skillOverridesJson)).toEqual({
      'test-driven-development': 'Use our checklist.',
      agentSkills: ['pdf-tools'],
    })
  })
})
