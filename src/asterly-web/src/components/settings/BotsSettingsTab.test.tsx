import { afterEach, describe, expect, it, vi } from 'vitest'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { BotsSettingsTab } from './BotsSettingsTab'
import { createBot, deleteBot, fetchAppSettings, fetchBotSkills } from '../../api/client'
import type { BotResponse } from '../../types/api'
import { ConfirmProvider } from '../ui/ConfirmDialog/ConfirmDialog'

vi.mock('../../api/client', () => ({
  createBot: vi.fn(),
  updateBot: vi.fn(),
  deleteBot: vi.fn(),
  fetchAppSettings: vi.fn(async () => ({ keepAwakeEnabled: false, automationEnabled: false, lockedKeys: [], approvalEffectiveMinimumPolicy: null })),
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

describe('Bot list row chips', () => {
  const baseBot = {
    id: 'b-1', name: 'Coder', roleDescription: 'r', systemPrompt: 'p', isEnabled: true,
    avatarIcon: 'Bot', avatarColor: '#6366f1', llmEndpointId: null, baseUrlOverride: null,
    hasApiKeyOverride: false, modelIdOverride: null, approvalPolicy: 'CriticalOnly' as const,
    pluginBindingsJson: '[]', mcpServerIdsJson: '[]', createdAt: '2026-12-01T10:00:00Z',
  }
  const plugin = (n: number) => ({
    id: `p-${n}`, name: `plugin-${n}`, kind: 'mcp', endpointOrCommand: '', isEnabled: true, configJson: '{}', createdAt: '2026-12-01T10:00:00Z',
  })

  it('hides the default approval policy and flags the exceptions', () => {
    render(
      <BotsSettingsTab
        bots={[baseBot, { ...baseBot, id: 'b-2', name: 'Free', approvalPolicy: 'None' }, { ...baseBot, id: 'b-3', name: 'Strict', approvalPolicy: 'Always' }]}
        endpoints={[]}
        plugins={[]}
        onBotsChange={vi.fn()}
      />,
    )

    expect(screen.queryByText('CriticalOnly')).not.toBeInTheDocument()
    expect(screen.getByText('No approval')).toBeInTheDocument()
    expect(screen.getByText('Approval: always')).toBeInTheDocument()
  })

  it('collapses plugin chips beyond three into a +N chip', () => {
    const plugins = [1, 2, 3, 4, 5].map(plugin)
    render(
      <BotsSettingsTab
        bots={[{ ...baseBot, pluginBindingsJson: JSON.stringify(plugins.map((p) => p.id)) }]}
        endpoints={[]}
        plugins={plugins}
        onBotsChange={vi.fn()}
      />,
    )

    expect(screen.getByText('plugin-3')).toBeInTheDocument()
    expect(screen.queryByText('plugin-4')).not.toBeInTheDocument()
    expect(screen.getByText('+2 more')).toHaveAttribute('title', 'plugin-4, plugin-5')
  })
})

describe('Bot form validation errors (issue 408)', () => {
  it('marks the name field invalid, describes it with the message and moves focus to it', async () => {
    const existing = {
      id: 'b-1', name: 'AuditBot', roleDescription: 'r', systemPrompt: 'p', isEnabled: true,
      avatarIcon: 'Bot', avatarColor: '#6366f1', llmEndpointId: null, baseUrlOverride: null,
      hasApiKeyOverride: false, modelIdOverride: null, approvalPolicy: 'CriticalOnly' as const,
      pluginBindingsJson: '[]', mcpServerIdsJson: '[]', createdAt: '2026-12-01T10:00:00Z',
    }
    render(<BotsSettingsTab bots={[existing]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new bot/i }))
    fireEvent.change(screen.getByLabelText('Bot Name'), { target: { value: 'AuditBot' } })
    fireEvent.click(screen.getByRole('button', { name: /create bot/i }))

    // The user is at the bottom of a scrollable dialog next to the submit button, so an
    // alert rendered above the body is invisible: the message has to land on the field.
    const name = screen.getByLabelText('Bot Name')
    await waitFor(() => expect(name).toHaveAttribute('aria-invalid', 'true'))
    expect(name).toHaveAccessibleDescription(/already exists/)
    await waitFor(() => expect(name).toHaveFocus())
    expect(createBot).not.toHaveBeenCalled()
  })
})

describe('Bot editor sections', () => {
  it('groups the fields under Identity, Instructions, Model, Tools and Approvals', () => {
    render(<BotsSettingsTab bots={[]} endpoints={[]} plugins={[]} onBotsChange={vi.fn()} />)
    fireEvent.click(screen.getByRole('button', { name: /new bot/i }))

    for (const [heading, field] of [
      ['Identity', 'Bot Name'],
      ['Instructions', 'System Prompt'],
      ['Model', 'LLM Endpoint'],
      ['Approvals', 'Approval Policy'],
    ] as const) {
      const section = screen.getByRole('heading', { name: heading }).closest('section')!
      expect(within(section).getByLabelText(field)).toBeInTheDocument()
    }
    const tools = screen.getByRole('heading', { name: 'Tools' }).closest('section')!
    expect(within(tools).getByText(/no plugins or mcp servers/i)).toBeInTheDocument()
  })
})

// Issue 717: `confirm({ action })` resolves whenever the user answers, which can be after
// a refresh replaced the list this render saw. The write-back must resolve against the
// latest list, so a row deleted elsewhere is not resurrected and a row added there survives.
describe('bot delete against a list refreshed while the dialog is open (issue 717)', () => {
  const bot = (id: string, name: string): BotResponse => ({
    id,
    name,
    roleDescription: 'r',
    systemPrompt: 'p',
    isEnabled: true,
    avatarIcon: 'Bot',
    avatarColor: '#6366f1',
    llmEndpointId: null,
    baseUrlOverride: null,
    hasApiKeyOverride: false,
    modelIdOverride: null,
    approvalPolicy: 'CriticalOnly',
    pluginBindingsJson: '[]',
    mcpServerIdsJson: '[]',
    createdAt: '2026-12-01T10:00:00Z',
  })

  const tab = (bots: BotResponse[], onBotsChange: (bots: BotResponse[]) => void) => (
    <ConfirmProvider>
      <BotsSettingsTab bots={bots} endpoints={[]} plugins={[]} onBotsChange={onBotsChange} />
    </ConfirmProvider>
  )

  it('writes back the refreshed list instead of the one from the render that opened the dialog', async () => {
    vi.mocked(deleteBot).mockResolvedValue(undefined)
    const onBotsChange = vi.fn()
    const opened = [bot('b-1', 'Coder'), bot('b-2', 'Tester')]
    const { rerender } = render(tab(opened, onBotsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete Coder' }))
    const dialog = await screen.findByRole('alertdialog')

    // Another window deleted Tester and created Audit while this dialog was open.
    const refreshed = [bot('b-1', 'Coder'), bot('b-3', 'Audit')]
    rerender(tab(refreshed, onBotsChange))

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete bot' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(deleteBot).toHaveBeenCalledWith('b-1')
    expect(onBotsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'b-3' })])
  })

  it('keeps a bot added during the bulk delete dialog and does not resurrect the deleted ones', async () => {
    vi.mocked(deleteBot).mockResolvedValue(undefined)
    const onBotsChange = vi.fn()
    const opened = [bot('b-1', 'Coder'), bot('b-2', 'Tester')]
    const { rerender } = render(tab(opened, onBotsChange))

    fireEvent.click(screen.getByLabelText('Select Coder'))
    fireEvent.click(screen.getByLabelText('Select Tester'))
    fireEvent.click(screen.getByRole('button', { name: 'Delete Selected' }))
    const dialog = await screen.findByRole('alertdialog')

    const refreshed = [bot('b-1', 'Coder'), bot('b-3', 'Audit')]
    rerender(tab(refreshed, onBotsChange))

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete bots' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    // `b-2` is gone in the refreshed list, so it is not re-deleted; `b-3` is untouched.
    expect(deleteBot).toHaveBeenCalledWith('b-1')
    expect(deleteBot).not.toHaveBeenCalledWith('b-2')
    expect(deleteBot).not.toHaveBeenCalledWith('b-3')
    expect(onBotsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'b-3' })])
  })

  it('reads the list at write-back time, not when the delete request started', async () => {
    let resolveDelete: () => void = () => undefined
    vi.mocked(deleteBot).mockImplementation(
      () =>
        new Promise<void>((resolve) => {
          resolveDelete = resolve
        }),
    )
    const onBotsChange = vi.fn()
    const { rerender } = render(tab([bot('b-1', 'Coder'), bot('b-2', 'Tester')], onBotsChange))

    fireEvent.click(screen.getByRole('button', { name: 'Delete Coder' }))
    const dialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete bot' }))
    await waitFor(() => expect(deleteBot).toHaveBeenCalledWith('b-1'))

    // A refresh lands while the DELETE is still in flight, after the ref would have been
    // read had it been captured at the top of `action`.
    rerender(tab([bot('b-1', 'Coder'), bot('b-3', 'Audit')], onBotsChange))
    await act(async () => {
      resolveDelete()
    })

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(onBotsChange).toHaveBeenCalledWith([expect.objectContaining({ id: 'b-3' })])
  })
})

// Issue 830: an organization-pinned approval floor has to be visible where the user picks the
// policy, and it must agree with what a run is actually clamped to.
describe('managed approval policy (issue 830)', () => {
  const approvalFloorResponse = (
    lockedKeys: string[],
    approvalEffectiveMinimumPolicy: 'None' | 'CriticalOnly' | 'Always' | null,
  ) => ({ keepAwakeEnabled: false, automationEnabled: false, lockedKeys, approvalEffectiveMinimumPolicy })

  const openFormWithLock = async (lockedKeys: string[], floor: 'None' | 'CriticalOnly' | 'Always' | null) => {
    vi.mocked(fetchAppSettings).mockResolvedValueOnce(approvalFloorResponse(lockedKeys, floor))
    openForm()
    const select = await screen.findByRole('combobox', { name: /approval policy/i })
    return select as HTMLSelectElement
  }

  it('marks the policy managed and refuses only the choices below the floor', async () => {
    const select = await openFormWithLock(['Approval:MinimumPolicy'], 'CriticalOnly')

    expect(screen.getByText('Managed')).toBeInTheDocument()
    // The control itself stays in the tab order and usable: hiding a constraint from a keyboard user is worse
    // than showing it, so only the individual refused choices are taken away.
    expect(select).toBeEnabled()
    expect(select.options[0]).toBeDisabled()
    expect(select.options[1]).not.toBeDisabled()
    expect(select.options[2]).not.toBeDisabled()
    expect(select.options[0]).toHaveTextContent(/not allowed by your organization \(minimum CriticalOnly\)/)
    // The reason is announced with the control, not only on hover.
    expect(select).toHaveAccessibleDescription(/organization sets the minimum approval policy/i)
  })

  it('leaves the dropdown untouched for an install that locks nothing', async () => {
    const select = await openFormWithLock([], null)

    expect(screen.queryByText('Managed')).not.toBeInTheDocument()
    for (const option of Array.from(select.options)) expect(option).not.toBeDisabled()
    expect(select).toHaveAccessibleDescription(/controls when this bot must ask/i)
  })

  it('keeps every choice available when the floor itself restricts nothing', async () => {
    // A deliberately-set floor of None is not the same fact as no floor, but it refuses nothing either.
    const select = await openFormWithLock(['Approval:MinimumPolicy'], 'None')

    for (const option of Array.from(select.options)) expect(option).not.toBeDisabled()
  })

  it('says the managed state is unavailable instead of reading as unlocked, and recovers on retry', async () => {
    vi.mocked(fetchAppSettings).mockRejectedValueOnce(new Error('Settings unavailable'))
    openForm()

    expect(await screen.findByText(/couldn.t read whether this setting is managed/i)).toBeInTheDocument()
    expect(screen.queryByText('Managed')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /retry/i }))
    await waitFor(() => expect(screen.queryByText(/couldn.t read whether this setting is managed/i)).not.toBeInTheDocument())
  })

  it('says the managed state is still being checked instead of reading as unlocked', async () => {
    // A read that has not answered is not the answer "nothing is locked". Seeding an empty list would
    // render the dropdown fully unlocked for the length of the fetch, which is the claim this checks.
    let resolveSettings: (value: ReturnType<typeof approvalFloorResponse>) => void = () => {}
    vi.mocked(fetchAppSettings).mockImplementationOnce(
      () => new Promise((resolve) => { resolveSettings = resolve }),
    )
    openForm()

    expect(await screen.findByText(/checking whether your organization manages this setting/i)).toBeInTheDocument()
    expect(screen.queryByText('Managed')).not.toBeInTheDocument()

    await act(async () => {
      resolveSettings(approvalFloorResponse(['Approval:MinimumPolicy'], 'CriticalOnly'))
    })
    expect(await screen.findByText('Managed')).toBeInTheDocument()
    expect(screen.queryByText(/checking whether your organization manages this setting/i)).not.toBeInTheDocument()
  })
})

// Issue 731: the bulk dialog builds its copy from the same set the action acts on, and a
// row that disappears before the user answers is reported instead of silently skipped.
describe('bulk delete copy versus what is actually removed (issue 731)', () => {
  const bot = (id: string, name: string): BotResponse => ({
    id,
    name,
    roleDescription: 'r',
    systemPrompt: 'p',
    isEnabled: true,
    avatarIcon: 'Bot',
    avatarColor: '#6366f1',
    llmEndpointId: null,
    baseUrlOverride: null,
    hasApiKeyOverride: false,
    modelIdOverride: null,
    approvalPolicy: 'CriticalOnly',
    pluginBindingsJson: '[]',
    mcpServerIdsJson: '[]',
    createdAt: '2026-12-01T10:00:00Z',
  })

  const tab = (bots: BotResponse[], onBotsChange: (bots: BotResponse[]) => void) => (
    <ConfirmProvider>
      <BotsSettingsTab bots={bots} endpoints={[]} plugins={[]} onBotsChange={onBotsChange} />
    </ConfirmProvider>
  )

  it('names exactly the bots it will delete while both are still in the list', async () => {
    vi.mocked(deleteBot).mockResolvedValue(undefined)
    render(tab([bot('b-1', 'Coder'), bot('b-2', 'Tester')], vi.fn()))

    fireEvent.click(screen.getByLabelText('Select Coder'))
    fireEvent.click(screen.getByLabelText('Select Tester'))
    fireEvent.click(screen.getByRole('button', { name: 'Delete Selected' }))
    const dialog = await screen.findByRole('alertdialog')

    expect(within(dialog).getByRole('heading', { level: 2 })).toHaveTextContent(
      'Delete 2 selected bots?',
    )
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete bots' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(deleteBot).toHaveBeenCalledTimes(2)
    expect(screen.queryByText(/already deleted elsewhere/)).not.toBeInTheDocument()
  })

  it('reports a bot that was deleted elsewhere while the dialog was open', async () => {
    vi.mocked(deleteBot).mockResolvedValue(undefined)
    const onBotsChange = vi.fn()
    const { rerender } = render(tab([bot('b-1', 'Coder'), bot('b-2', 'Tester')], onBotsChange))

    fireEvent.click(screen.getByLabelText('Select Coder'))
    fireEvent.click(screen.getByLabelText('Select Tester'))
    fireEvent.click(screen.getByRole('button', { name: 'Delete Selected' }))
    const dialog = await screen.findByRole('alertdialog')

    // Another window removed Tester after this dialog was built.
    rerender(tab([bot('b-1', 'Coder')], onBotsChange))

    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete bots' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())

    expect(deleteBot).toHaveBeenCalledTimes(1)
    expect(deleteBot).toHaveBeenCalledWith('b-1')
    expect(screen.getByText(/1 of 2 was already deleted elsewhere/)).toBeInTheDocument()
  })
})
