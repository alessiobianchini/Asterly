/**
 * The plugin types the "Add Plugin" flow offers, and the values each type
 * pre-fills. Kind strings must stay aligned with the `IBotPluginProvider.Kind`
 * values registered in the API (see src/Asterly.Api/Plugins).
 */
export interface PluginTypeOption {
  kind: string
  /** Radio label; also the accessible name of the type control. */
  label: string
  blurb: string
  defaultName: string
  defaultEndpointOrCommand: string
  defaultConfigJson: string
}

export const PLUGIN_TYPES: readonly PluginTypeOption[] = [
  {
    kind: 'builtin:github',
    label: 'GitHub',
    blurb: 'Issues and pull requests through the GitHub API.',
    defaultName: 'GitHub',
    defaultEndpointOrCommand: 'https://api.github.com',
    defaultConfigJson: JSON.stringify({ owner: '', repo: '', token: '' }, null, 2),
  },
  {
    kind: 'builtin:azure-devops',
    label: 'Azure DevOps',
    blurb: 'Work items and pipelines through Azure DevOps.',
    defaultName: 'AzureDevOps',
    defaultEndpointOrCommand: 'https://dev.azure.com',
    defaultConfigJson: JSON.stringify({ organization: '', project: '', pat: '' }, null, 2),
  },
  {
    kind: 'builtin:jira',
    label: 'Jira',
    blurb: 'Issues from a Jira Cloud site.',
    defaultName: 'Jira',
    defaultEndpointOrCommand: '',
    defaultConfigJson: JSON.stringify({ projectKey: '', email: '', token: '' }, null, 2),
  },
  {
    kind: 'builtin:cli-agent',
    label: 'Desktop CLI Agent',
    blurb: 'Run a coding agent CLI inside a workspace folder.',
    defaultName: 'CliAgent',
    defaultEndpointOrCommand: 'claude',
    defaultConfigJson: JSON.stringify({ allowedWorkspaces: '', timeoutSeconds: '120' }, null, 2),
  },
  {
    kind: 'builtin:terminal',
    label: 'Local Terminal',
    blurb: 'Run shell commands in allowed workspace folders.',
    defaultName: 'LocalTerminal',
    defaultEndpointOrCommand: 'powershell',
    defaultConfigJson: JSON.stringify({ allowedWorkspaces: '', timeoutSeconds: '60' }, null, 2),
  },
  {
    kind: 'builtin:web-search',
    label: 'Web Search',
    blurb: 'Search and fetch public web pages.',
    defaultName: 'WebSearch',
    defaultEndpointOrCommand: 'https://api.duckduckgo.com',
    defaultConfigJson: JSON.stringify({ provider: 'duckduckgo', apiKey: '' }, null, 2),
  },
  {
    kind: 'builtin:sql-readonly',
    label: 'SQL Read-Only',
    blurb: 'Run SELECT-only queries against a database.',
    defaultName: 'SqlReadOnly',
    defaultEndpointOrCommand: 'Data Source=mafbot.db',
    defaultConfigJson: JSON.stringify({ maxRows: '50' }, null, 2),
  },
  {
    kind: 'builtin:notifier',
    label: 'Webhook Notifier',
    blurb: 'Post run notifications to an incoming webhook.',
    defaultName: 'Notifier',
    defaultEndpointOrCommand: '',
    defaultConfigJson: '{}',
  },
  {
    kind: 'MCP',
    label: 'MCP',
    blurb: 'An MCP server over stdio or HTTP-SSE.',
    defaultName: '',
    defaultEndpointOrCommand: '',
    defaultConfigJson: '{}',
  },
  {
    kind: 'Plugin',
    label: 'Plugin',
    blurb: 'A custom plugin assembly.',
    defaultName: '',
    defaultEndpointOrCommand: '',
    defaultConfigJson: '{}',
  },
]

export function pluginTypeByKind(kind: string): PluginTypeOption | undefined {
  return PLUGIN_TYPES.find((option) => option.kind === kind)
}
