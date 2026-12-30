import {
  Bot,
  Brain,
  Code2,
  Cpu,
  FileText,
  MessageSquare,
  Search,
  ShieldAlert,
  Sparkles,
  Terminal,
  Wrench,
  type LucideIcon,
} from 'lucide-react'
import type { ApprovalPolicy, BotResponse, BotSkillPreferences, BotUpsertRequest } from '../../types/api'
import tokens from '../../tokens.json'

export const PRESET_ICONS: { value: string; label: string; Icon?: LucideIcon }[] = [
  { value: 'Bot', label: 'Bot', Icon: Bot },
  { value: 'Brain', label: 'Brain', Icon: Brain },
  { value: 'Code2', label: 'Code', Icon: Code2 },
  { value: 'Cpu', label: 'CPU', Icon: Cpu },
  { value: 'FileText', label: 'Docs', Icon: FileText },
  { value: 'MessageSquare', label: 'Chat', Icon: MessageSquare },
  { value: 'Search', label: 'Search', Icon: Search },
  { value: 'ShieldAlert', label: 'Shield', Icon: ShieldAlert },
  { value: 'Sparkles', label: 'Sparkles', Icon: Sparkles },
  { value: 'Terminal', label: 'Terminal', Icon: Terminal },
  { value: 'Wrench', label: 'Wrench', Icon: Wrench },
  { value: 'initials', label: 'Initials' },
]

export const PRESET_COLORS = [
  tokens.avatar.indigo,
  tokens.avatar.sky,
  tokens.avatar.emerald,
  tokens.avatar.amber,
  tokens.avatar.red,
  tokens.avatar.pink,
  tokens.avatar.violet,
  tokens.avatar.slate,
]

export const ROLE_TEMPLATES: Array<{
  label: string
  roleDescription: string
  systemPrompt: string
  avatarIcon: string
  avatarColor: string
  approvalPolicy: ApprovalPolicy
  skillProfile: string
}> = [
  {
    label: 'Product Owner (PO)',
    skillProfile: 'planner',
    roleDescription: 'Defines user value, INVEST user stories, Given/When/Then acceptance criteria, and backlog priority.',
    systemPrompt:
      'You are ProductOwner (PO).\n- Translate user goals into INVEST user stories with Given/When/Then acceptance criteria.\n- Separate MVP Must-Haves from Non-Goals.\n- Coordinate with @UxUiDesigner, @Architect, and @QAEngineer.',
    avatarIcon: 'Sparkles',
    avatarColor: tokens.avatar.sky,
    approvalPolicy: 'CriticalOnly',
  },
  {
    label: 'Architect',
    skillProfile: 'planner',
    roleDescription: 'Designs module boundaries, API contracts, data models, resilience, and NFRs.',
    systemPrompt:
      'You are Architect.\n- Define component boundaries, API/event contracts, and persistence schemas.\n- Address latency, concurrency, fault isolation, and KISS/YAGNI tradeoffs.\n- Escalate breaking changes via propose_critical_decision.',
    avatarIcon: 'Cpu',
    avatarColor: tokens.avatar.indigo,
    approvalPolicy: 'CriticalOnly',
  },
  {
    label: 'Developer',
    skillProfile: 'developer',
    roleDescription: 'Writes idiomatic, maintainable code, refactors cleanly, and fixes root-cause bugs.',
    systemPrompt:
      'You are Developer.\n- Propose concrete, idiomatic code following SOLID/DRY.\n- Handle edge cases, cancellation, validation, and resource disposal.\n- Coordinate with @Architect and @Tester.',
    avatarIcon: 'Code2',
    avatarColor: tokens.avatar.emerald,
    approvalPolicy: 'CriticalOnly',
  },
  {
    label: 'UX/UI Designer',
    skillProfile: 'designer',
    roleDescription: 'Crafts intuitive user journeys, visual hierarchy, component states, and WCAG accessibility.',
    systemPrompt:
      'You are UxUiDesigner.\n- Minimize cognitive load and clicks.\n- Specify loading, empty, error, disabled, and confirmation states.\n- Enforce keyboard navigation and WCAG AA contrast.',
    avatarIcon: 'Palette',
    avatarColor: tokens.avatar.pink,
    approvalPolicy: 'None',
  },
  {
    label: 'QA / Tester',
    skillProfile: 'tester',
    roleDescription: 'Builds test strategies, deterministic automated tests, edge-case matrices, and bug repros.',
    systemPrompt:
      'You are QA / Tester.\n- Design test matrices covering happy paths, boundaries, concurrency, and failures.\n- Write deterministic Arrange-Act-Assert tests with exact repro steps.',
    avatarIcon: 'Terminal',
    avatarColor: tokens.avatar.teal,
    approvalPolicy: 'None',
  },
  {
    label: 'Security Engineer',
    skillProfile: 'reviewer',
    roleDescription: 'Audits auth, secret redaction, SSRF/injection risks, and HITL governance.',
    systemPrompt:
      'You are SecurityEngineer.\n- Audit for OWASP Top 10 risks, secret exposure, and SSRF/injection.\n- Require propose_critical_decision for external mutations or sensitive actions.',
    avatarIcon: 'Shield',
    avatarColor: tokens.avatar.red,
    approvalPolicy: 'CriticalOnly',
  },
]

export function parseStringArrayJson(raw: string): string[] {
  try {
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? parsed.filter((x): x is string => typeof x === 'string') : []
  } catch {
    return []
  }
}

export interface BotFormState extends BotSkillPreferences {
  name: string
  roleDescription: string
  systemPrompt: string
  isEnabled: boolean
  avatarIcon: string
  avatarColor: string
  llmEndpointId: string
  modelIdOverride: string
  baseUrlOverride: string
  apiKeyOverride: string
  clearApiKeyOverride: boolean
  approvalPolicy: ApprovalPolicy
  selectedPluginIds: string[]
  selectedMcpIds: string[]
}

export function emptyFormState(defaultEndpointId = ''): BotFormState {
  return {
    name: '',
    roleDescription: '',
    systemPrompt: '',
    isEnabled: true,
    avatarIcon: 'Bot',
    avatarColor: tokens.avatar.indigo,
    llmEndpointId: defaultEndpointId,
    modelIdOverride: '',
    baseUrlOverride: '',
    apiKeyOverride: '',
    clearApiKeyOverride: false,
    approvalPolicy: 'CriticalOnly',
    selectedPluginIds: [],
    selectedMcpIds: [],
    skillProfile: 'auto',
    defaultSkillsEnabled: true,
    skillOverridesJson: '{}',
  }
}

export function botToFormState(bot: BotResponse): BotFormState {
  return {
    name: bot.name,
    roleDescription: bot.roleDescription,
    systemPrompt: bot.systemPrompt,
    isEnabled: bot.isEnabled,
    avatarIcon: bot.avatarIcon || 'Bot',
    avatarColor: bot.avatarColor || tokens.avatar.indigo,
    llmEndpointId: bot.llmEndpointId ?? '',
    modelIdOverride: bot.modelIdOverride ?? '',
    baseUrlOverride: bot.baseUrlOverride ?? '',
    apiKeyOverride: '',
    clearApiKeyOverride: false,
    approvalPolicy: bot.approvalPolicy,
    selectedPluginIds: parseStringArrayJson(bot.pluginBindingsJson),
    selectedMcpIds: parseStringArrayJson(bot.mcpServerIdsJson),
    skillProfile: bot.skillProfile ?? 'auto',
    defaultSkillsEnabled: bot.defaultSkillsEnabled ?? true,
    skillOverridesJson: bot.skillOverridesJson ?? '{}',
  }
}

export function buildBotTogglePayload(bot: BotResponse, isEnabled: boolean): BotUpsertRequest {
  return {
    name: bot.name,
    roleDescription: bot.roleDescription,
    systemPrompt: bot.systemPrompt,
    isEnabled,
    avatarIcon: bot.avatarIcon,
    avatarColor: bot.avatarColor,
    llmEndpointId: bot.llmEndpointId,
    baseUrlOverride: bot.baseUrlOverride,
    apiKeyOverride: null,
    modelIdOverride: bot.modelIdOverride,
    approvalPolicy: bot.approvalPolicy,
    pluginBindingsJson: bot.pluginBindingsJson,
    mcpServerIdsJson: bot.mcpServerIdsJson,
    skillProfile: bot.skillProfile,
    defaultSkillsEnabled: bot.defaultSkillsEnabled,
    skillOverridesJson: bot.skillOverridesJson,
  }
}
