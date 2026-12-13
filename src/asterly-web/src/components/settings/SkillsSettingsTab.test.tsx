import { afterEach, describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { SkillsSettingsTab } from './SkillsSettingsTab'
import { fetchAgentSkills } from '../../api/client'
import type { AgentSkillsResponse } from '../../types/api'

vi.mock('../../api/client', () => ({ fetchAgentSkills: vi.fn() }))

afterEach(() => vi.clearAllMocks())

const response: AgentSkillsResponse = {
  globalFolder: 'C:\\Users\\me\\AppData\\Local\\MAFBot\\skills',
  skills: [
    { name: 'pdf-tools', description: 'Work with PDFs.', source: 'global', path: 'C:\\g\\pdf-tools', active: true, room: null, overriddenInRooms: [] },
    { name: 'review', description: 'Review code (global).', source: 'global', path: 'C:\\g\\review', active: false, room: null, overriddenInRooms: ['dev-room'] },
    { name: 'review', description: 'Review code (room).', source: 'room', path: 'C:\\ws\\.claude\\skills\\review', active: true, room: 'dev-room', overriddenInRooms: [] },
  ],
  invalid: [{ path: 'C:\\g\\broken\\SKILL.md', reason: 'Frontmatter needs a description.', room: null }],
}

describe('SkillsSettingsTab', () => {
  it('lists each skill with its source, path and whether it is overridden, and the invalid ones with the reason', async () => {
    vi.mocked(fetchAgentSkills).mockResolvedValue(response)
    render(<SkillsSettingsTab />)

    expect(await screen.findByRole('heading', { name: 'Skills' })).toBeInTheDocument()
    expect(screen.getByText(/C:\\Users\\me\\AppData\\Local\\MAFBot\\skills/)).toBeInTheDocument()
    const rows = screen.getAllByRole('listitem').filter((li) => li.getAttribute('data-skill') !== null)
    expect(rows).toHaveLength(3)
    expect(within(rows[0]).getByText('pdf-tools')).toBeInTheDocument()
    expect(within(rows[0]).getByText('Global')).toBeInTheDocument()
    expect(within(rows[1]).getByText('Overridden in dev-room')).toBeInTheDocument()
    expect(within(rows[2]).getByText(/Room: dev-room/)).toBeInTheDocument()
    expect(within(rows[2]).getByText('C:\\ws\\.claude\\skills\\review')).toBeInTheDocument()
    expect(screen.getByText(/Frontmatter needs a description\./)).toBeInTheDocument()
  })

  it('explains where to put skills when there are none', async () => {
    vi.mocked(fetchAgentSkills).mockResolvedValue({ globalFolder: 'C:\\skills', skills: [], invalid: [] })
    render(<SkillsSettingsTab />)

    expect(await screen.findByText(/no skills found/i)).toBeInTheDocument()
  })

  it('shows an alert when the list cannot be loaded', async () => {
    vi.mocked(fetchAgentSkills).mockRejectedValue(new Error('Server down'))
    render(<SkillsSettingsTab />)

    expect(await screen.findByRole('alert')).toHaveTextContent('Server down')
  })

  // #545: one folder can be allowed by two rooms, so the same path appears in more than one row. Rows keyed on the
  // path alone collide, and React then attaches a badge to the wrong row.
  it('gives every row a unique key when two rooms share one folder', async () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {})
    vi.mocked(fetchAgentSkills).mockResolvedValue({
      globalFolder: 'C:\\skills',
      skills: [
        { name: 'review', description: 'Review code (alpha).', source: 'room', path: 'C:\\shared\\.claude\\skills\\review', active: true, room: 'alpha-room', overriddenInRooms: [] },
        { name: 'review', description: 'Review code (bravo).', source: 'room', path: 'C:\\shared\\.claude\\skills\\review', active: true, room: 'bravo-room', overriddenInRooms: [] },
      ],
      invalid: [
        { path: 'C:\\shared\\.claude\\skills\\broken\\SKILL.md', reason: 'Frontmatter needs a description.', room: 'alpha-room' },
        { path: 'C:\\shared\\.claude\\skills\\broken\\SKILL.md', reason: 'Frontmatter needs a description.', room: 'bravo-room' },
      ],
    })
    const { container } = render(<SkillsSettingsTab />)

    expect(await screen.findByText('Review code (alpha).')).toBeInTheDocument()
    expect(screen.getByText('Review code (bravo).')).toBeInTheDocument()
    const keys = [...container.querySelectorAll('li[data-skill]')].map((li) => li.textContent)
    expect(keys).toHaveLength(2)
    expect(screen.getAllByText(/Frontmatter needs a description\./)).toHaveLength(2)
    expect(error).not.toHaveBeenCalled()
    error.mockRestore()
  })

  // #548: a room whose allowed-folders value cannot be read has no file to point at, so the row must not print a
  // dangling "<path>: " prefix. Two such rooms must also stay distinct rows, which the path-less key has to handle.
  it('names the room without a path when its allowed folders cannot be read', async () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {})
    vi.mocked(fetchAgentSkills).mockResolvedValue({
      globalFolder: 'C:\\skills',
      skills: [],
      invalid: [
        { path: '', reason: "The room's allowed folders could not be read", room: 'alpha-room' },
        { path: '', reason: "The room's allowed folders could not be read", room: 'bravo-room' },
      ],
    })
    render(<SkillsSettingsTab />)

    // The panel renders a loading list first, so wait for the response to land before counting rows.
    expect(await screen.findByText('alpha-room')).toBeInTheDocument()
    const rows = screen.getAllByRole('listitem')
    expect(rows).toHaveLength(2)
    // Each row names its room and then the reason, with nothing dangling in front of the room name.
    expect(rows[0]).toHaveTextContent(/^alpha-room: The room's allowed folders could not be read$/)
    expect(rows[1]).toHaveTextContent(/^bravo-room: The room's allowed folders could not be read$/)
    expect(error).not.toHaveBeenCalled()
    error.mockRestore()
  })

  it('marks the panel busy and says so while the list is loading', async () => {
    vi.mocked(fetchAgentSkills).mockReturnValue(new Promise(() => {}))
    render(<SkillsSettingsTab />)

    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent(/loading skills/i)
    expect(screen.getByRole('region', { name: 'Skills' })).toHaveAttribute('aria-busy', 'true')
    expect(screen.queryAllByRole('listitem')).toHaveLength(0)
  })

  it('announces how many skills loaded once the list arrives', async () => {
    vi.mocked(fetchAgentSkills).mockResolvedValue(response)
    render(<SkillsSettingsTab />)

    expect(await screen.findByRole('status')).toHaveTextContent(/3 skills/i)
    expect(screen.getByRole('region', { name: 'Skills' })).toHaveAttribute('aria-busy', 'false')
  })

  it('repeats the global folder when there are no skills', async () => {
    vi.mocked(fetchAgentSkills).mockResolvedValue({ globalFolder: 'C:\\skills', skills: [], invalid: [] })
    render(<SkillsSettingsTab />)

    const empty = await screen.findByText(/no skills found/i)
    expect(empty).toHaveTextContent('C:\\skills')
  })

  it('retries the load from the error state', async () => {
    vi.mocked(fetchAgentSkills)
      .mockRejectedValueOnce(new Error('Server down'))
      .mockResolvedValue(response)
    render(<SkillsSettingsTab />)

    await screen.findByRole('alert')
    fireEvent.click(screen.getByRole('button', { name: /try again/i }))

    expect(await screen.findByText('pdf-tools')).toBeInTheDocument()
    expect(fetchAgentSkills).toHaveBeenCalledTimes(2)
  })
})
