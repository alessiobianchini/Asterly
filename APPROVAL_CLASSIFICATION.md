# Approval classification

The registry classifies runtime tool calls using explicit tool names and, when available, their arguments. Unknown names default to Tier 3; words such as `read` or `search` do not imply safety. The tiers below decide **normal mode** only: in Turbo Mode the registry is not consulted for approval and no call is ever prompted (see [decision 0008](docs/decisions/0008-turbo-mode-full-permissions.md)).

## Approval matrix

| Tier | Normal mode | Turbo Mode | Typical use |
|---|---|---|---|
| Tier 0 — Safe/read-only | Auto-approve | Auto-run, no prompt | Search, list, read-only Git inspection, `run_tests`, lint/typecheck tools |
| Tier 1 — Reversible workspace work | Human approval | Auto-run, no prompt | File create/edit/write, workspace build, `dotnet test`, `npm test`, `git add`, local `git commit` |
| Tier 2 — Destructive/shared state | Human approval | Auto-run, no prompt | File deletion, `git reset --hard`, `git clean -fd`, ordinary `git push` |
| Tier 3 — External/high impact | Human approval | Auto-run, no prompt | Credential access, arbitrary shell, recursive deletion, force push, external HTTP mutations, publishing, notifications, agent/CLI calls |

`ApprovalClassificationRegistry.RequiresApproval` is the single tier gate for normal mode. Existing per-bot `ApprovalPolicy.Always` and explicit critical-decision approvals remain additive gates; they can require more review but cannot lower a tier's requirement. For compatibility, a bot explicitly configured with `ApprovalPolicy.None` continues to bypass normal-mode prompts. **Turbo Mode bypasses every one of these gates, `Always` included**: `RuntimeAgentFactory` suppresses the approval wrapper when the room has Turbo Mode on, so the tier of a call never changes what happens in a Turbo room.

## Built-in tools

| Tool(s) | Default tier | Context rules |
|---|---:|---|
| `terminal_exec`, `terminal_exec_critical`, `shell` | Contextual | Read-only allowlisted command → Tier 0; tests/build/lint/typecheck, workspace file writes, `git add`, or local `git commit` → Tier 1; `git reset --hard`, `git clean -f`, ordinary `git push` → Tier 2; unknown commands, path traversal/absolute paths, recursive deletion, `sudo`, SQL mutation, publishing, external HTTP mutation, and force push → Tier 3 |
| `github_list_issues`, `github_get_repo_info` | Tier 0 | Read-only API calls |
| `github_create_issue` | Tier 3 | Writes to a remote repository |
| `jira_search_issues`, `jira_get_issue` | Tier 0 | Read-only API calls |
| `jira_create_issue`, `devops_create_work_item` | Tier 3 | Writes to an external project service |
| `devops_query_work_items`, `devops_get_work_item` | Tier 0 | Read-only API calls |
| `web_search`, `web_fetch`, `sql_query_readonly` | Tier 0 | Read-only queries |
| `cli_run_agent`, `notify_webhook`, `propose_critical_decision` | Tier 3 | Agent execution, external notification, or critical decision |
| MCP-provided and other custom tools | Tier 3 | Unknown capabilities fail closed unless explicitly classified by an override; call-context risks can still raise the tier |

The app currently exposes no recursive agent-spawn tool and has no agent-depth model. Consequently, the recursive-spawn threshold from Issue #26 cannot be detected or tested in this runtime; it is not claimed as implemented.

## Outbound tools after a private read

`web_fetch` and `web_search` are Tier 0, but for `CriticalOnly` bots outside Turbo Mode they need approval once the run has called any other tool (file, terminal, SQL, MCP and so on; unknown tools count too). This blocks the read-then-exfiltrate pattern: a prompt-injected page cannot make a bot read `.env` and send it in a URL without a human seeing it. A run that only searches or fetches pages is not prompted. The state is per run and is shared by every bot in that run. Each escalation writes an `approval.taint` audit entry. `Always` bots already approve every call; `None` bots and Turbo Mode keep their existing opt-out behaviour.

## Overrides

`Approvals:ApprovalOverrides` accepts a JSON object mapping tool names to `Tier0`, `Tier1`, `Tier2`, or `Tier3`, for example:

```json
"Approvals": {
  "ApprovalOverrides": {
    "write_file": "Tier0",
    "shell": "Tier3"
  }
}
```

Invalid tier names fail application startup. Overrides can classify unknown tools and promote or demote known Tier 0/1 tool names. Known Tier 2/3 tools retain their minimum tier, and contextual hazards such as path traversal or destructive commands always raise the effective tier. Overrides are keyed by name, not provider: they affect every tool with that name. Keep configuration under version control only when it contains no secrets.

A custom or MCP tool whose name matches a low-risk classified tool from another provider is rejected when the agent is created, unless an explicit override is configured for that name. Rename the tool or set an override only after reviewing its behavior.

## Runtime metadata and measurement

Each runtime tool is wrapped with `mafbot.approval` metadata containing its effective tier, whether its classification is context-sensitive, and the classification source (`built-in`, `override`, `built-in+override`, or `fail-closed`). The metadata reflects the same registry used by approval decisions; it does not let an untrusted tool provider lower its own tier.

The `mafbot.run.approval_requests` histogram records the number of human approval prompts requested for each run, tagged by normal or Turbo mode. This provides a baseline for comparing approval friction; demonstrating a 50% reduction still requires collecting and comparing production data.

Automated tests cover the tier/mode matrix and approval flows, but not the complete browser-based edit -> test -> commit workflow in both modes.

## Scope and limits

The current providers do not expose dedicated file-editor, `run_tests`, LSP, or recursive-agent-spawn tools. The registry includes explicit names for file operations and test tools; custom providers must configure an override for those names. Local terminal commands are classified from their actual command arguments. The app has no recursive agent-spawn tool or agent-depth model, so the recursive-spawn threshold from Issue #26 cannot be detected or tested in this runtime.
