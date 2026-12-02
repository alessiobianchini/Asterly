import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { BotsSettingsTab } from './BotsSettingsTab'
import { createBot, fetchBotSkills } from '../../api/client'

vi.mock('../../api/client', () => ({
  createBot: vi.fn(),
  updateBot: vi.fn(),
  deleteBot: vi.fn(),
  fetchBotSkills: vi.fn(async () => ({
    skills: [
      {
        id: 'verification-before-completion', name: 'Evidence before claims',
        purpose: 'Verify completion claims.', instructions: 'Report actual evidence.',
        sourceUrl: 'https://github.com/obra/superpowers/blob/pinned/skills/verification-before-completion/SKILL.md',
        license: 'MIT', licenseUrl: 'https://github.com/obra/superpowers/blob/pinned/LICENSE',
      },
      {
        id: 'test-driven-development', name: 'Test-driven development',
        purpose: 'Specify behavior first.', instructions: 'Run a failing test first.',
        sourceUrl: 'https://github.com/obra/superpowers/blob/pinned/skills/test-driven-development/SKILL.md',
        license: 'MIT', licenseUrl: 'https://github.com/obra/superpowers/blob/pinned/LICENSE',
      },
    ],
    profiles: [
      { id: 'general', name: 'General / research', botNames: ['Researcher'], skillIds: [] },
      { id: 'developer', name: 'Developer', botNames: ['Developer'], skillIds: ['test-driven-development'] },
    ],
    licenseNotice: 'MIT License - Copyright Jesse Vincent',
  })),
}))

afterEach(() => vi.clearAllMocks())

function openForm() {
  render(<BotsSettingsTab bots={[]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />)
  fireEvent.click(screen.getByRole('button', { name: /new bot/i }))
  fireEvent.change(screen.getByLabelText('Bot Name'), { target: { value: 'CustomBot' } })
}

describe('Bot default skills', () => {
  it('shows provenance, maps an explicit role, and saves customization and per-skill disable', async () => {
    openForm()
    fireEvent.click(screen.getByRole('button', { name: /browse and customize skills/i }))
    const profile = await screen.findByLabelText('Skill role profile')
    fireEvent.change(profile, { target: { value: 'developer' } })
    expect(screen.getByRole('link', { name: 'Source: Test-driven development' }))
      .toHaveAttribute('href', expect.stringContaining('/skills/test-driven-development/SKILL.md'))
    fireEvent.change(screen.getByLabelText('Instructions: Test-driven development'), { target: { value: 'Team regression checklist' } })
    fireEvent.click(screen.getByLabelText('Enable Evidence before claims'))
    fireEvent.click(screen.getByRole('button', { name: /create bot/i }))
    await waitFor(() => expect(createBot).toHaveBeenCalled())
    const payload = vi.mocked(createBot).mock.calls[0][0]
    expect(payload).toMatchObject({ skillProfile: 'developer', defaultSkillsEnabled: true })
    expect(JSON.parse(payload.skillOverridesJson!)).toEqual({
      'test-driven-development': 'Team regression checklist',
      'verification-before-completion': null,
    })
  })

  it('can disable all defaults without loading the catalog or changing tool bindings', async () => {
    openForm()
    fireEvent.click(screen.getByLabelText('Enable default skills'))
    fireEvent.click(screen.getByRole('button', { name: /create bot/i }))
    await waitFor(() => expect(createBot).toHaveBeenCalled())
    expect(createBot).toHaveBeenCalledWith(expect.objectContaining({
      defaultSkillsEnabled: false, pluginBindingsJson: '[]', mcpServerIdsJson: '[]',
    }))
  })

  it('uses general guidance for unknown names and restores bundled text after customization', async () => {
    openForm()
    fireEvent.click(screen.getByRole('button', { name: /browse and customize skills/i }))
    const instructions = await screen.findByLabelText('Instructions: Evidence before claims')
    expect(screen.queryByLabelText('Instructions: Test-driven development')).not.toBeInTheDocument()
    fireEvent.change(instructions, { target: { value: 'A custom evidence rule' } })
    fireEvent.click(screen.getByRole('button', { name: 'Restore bundled Evidence before claims' }))
    expect(instructions).toHaveValue('Report actual evidence.')
    fireEvent.click(screen.getByRole('button', { name: /create bot/i }))
    await waitFor(() => expect(createBot).toHaveBeenCalled())
    expect(createBot).toHaveBeenCalledWith(expect.objectContaining({ skillOverridesJson: '{}' }))
  })

  it('reports a catalog failure and lets the user retry without changing preferences', async () => {
    vi.mocked(fetchBotSkills).mockRejectedValueOnce(new Error('Catalog unavailable'))
    openForm()
    fireEvent.click(screen.getByRole('button', { name: /browse and customize skills/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Catalog unavailable')
    fireEvent.click(screen.getByRole('button', { name: /browse and customize skills/i }))
    expect(await screen.findByLabelText('Skill role profile')).toHaveValue('auto')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })
})
