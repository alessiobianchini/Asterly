# Role-based default skills

Asterly bundles six concise, adapted prompt skills (plus two of its own, below) for its technical collaboration bots. These are instructions,
not executable plugins, third-party skill installers, or a general-purpose `SKILL.md` runtime. No network download
occurs when selecting or running them. Existing bot prompts, plugin bindings, approval policies, and room behavior
are preserved. This implements [alessiobianchini/Asterly#37](https://github.com/alessiobianchini/Asterly/issues/37);
it does not add bot/room workflows or folder indexing.

## Source selection and license review

Research snapshot: **2026-12-01**. Compare established public skill collections using GitHub's REST
`stargazers_count` as a transparent, reproducible adoption proxy. The comparison is a small candidate set,
**not an exhaustive ranking**, and stars measure attention, not quality, safety, active users, or legal suitability.
Candidates needed broad adoption (over 10,000 stars), inspectable source, relevant reusable guidance, and a license
permitting adaptation and redistribution. Capability fit and license review take precedence over star count.

| Candidate | Stars observed | License evidence | Decision |
| --- | ---: | --- | --- |
| [obra/superpowers](https://github.com/obra/superpowers) | 331,372 | [MIT, pinned license](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/LICENSE), Copyright (c) 2025 Jesse Vincent | Selected: focused debugging, testing, planning, review, and evidence guidance fits Asterly's existing roles without adding capabilities. |
| [anthropics/skills](https://github.com/anthropics/skills) | 203,067 | [Pinned README](https://github.com/anthropics/skills/blob/e4bb5d960d87126ff3b3a8af1a104b7db67560ba/README.md) describes many skills as Apache-2.0; repository API returned no root SPDX license. Individual skill notices must be checked before reuse. | Compared, not incorporated: many examples assume document/file tooling and a Claude skill-loading environment not provided by Asterly. No content adapted. |
| [github/awesome-copilot](https://github.com/github/awesome-copilot) | 41,732 | [MIT, pinned license](https://github.com/github/awesome-copilot/blob/c6c7ee0fccacd621aa968a4aa2a486caafe6e794/LICENSE), Copyright GitHub, Inc. | Compared, not incorporated: a broad alternative, but a second overlapping instruction collection was unnecessary for this small baseline. |

Reproduce the popularity signal (counts will change):

```powershell
gh api repos/obra/superpowers --jq '{stars: .stargazers_count, license: .license.spdx_id}'
gh api repos/anthropics/skills --jq '{stars: .stargazers_count, license: .license.spdx_id}'
gh api repos/github/awesome-copilot --jq '{stars: .stargazers_count, license: .license.spdx_id}'
```

The selected source's actual license text was inspected, not just its API label. MIT permits modification and
redistribution subject to preserving its copyright and permission notice. The full notice is bundled in
`DefaultSkillCatalog.LicenseNotice`, returned by the catalog API, and displayed in the editor's attribution
disclosure, including in the packaged application.

All adaptations are pinned to **obra/superpowers@22f0b463e7a5e579904dd6211a520321035526f7**:

| Bundled skill | Source | Adaptation for Asterly |
| --- | --- | --- |
| Evidence before claims | [verification-before-completion](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/skills/verification-before-completion/SKILL.md) | Separate observations from assumptions, cite available evidence, and disclose unexecuted checks. |
| Systematic debugging | [systematic-debugging](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/skills/systematic-debugging/SKILL.md) | Reproduce, trace the failing boundary, and test one cause rather than stacking speculative fixes. |
| Test-driven development | [test-driven-development](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/skills/test-driven-development/SKILL.md) | Propose observable tests first; only claim red/green execution when authorized tools actually ran them. |
| Scoped planning | [writing-plans](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/skills/writing-plans/SKILL.md) | Small scoped steps with acceptance checks; no automatic planning files, commits, worktrees, or subagents. |
| Design exploration | [brainstorming](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/skills/brainstorming/SKILL.md) | Clarify material unknowns and compare feasible approaches without imposing the upstream orchestration workflow. UI-state/accessibility guidance follows Asterly's existing designer role. |
| Evidence-based review | [receiving-code-review](https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7/skills/receiving-code-review/SKILL.md) | Check feedback against actual context, distinguish demonstrated defects from assumptions, and explain actionable mitigations. |

These are shortened, rewritten adaptations, not verbatim upstream skill files. Upstream instructions to install
skills, require other skills, spawn agents, write documents, commit changes, or invoke unavailable tools are omitted.
License/source links remain visible when users customize the adapted text; those links describe its origin, not
upstream endorsement of user edits. Updates require a reviewed code change rather than silently fetching a new version.

## Asterly's own skills

Two skills are written for this project and are not adapted from upstream. Their source is this file and they use
the repository's MIT licence (`LICENSE`).

<a id="asterly-conventions"></a>
<a id="memory-first"></a>

| Skill | Purpose |
| --- | --- |
| Asterly conventions | Stack and test commands, Conventional Commits without AI trailers, small PRs, CI green on the head SHA before asking for a merge, bots never merge unless the supervisor names that PR and head SHA (AGENTS.md "Merging by bots", decision 0021), off-limits areas (#113), work only in the assigned `asterly-work` worktree. |
| Memory first | Call `memory_search` before re-reading files or re-deriving decisions, read a file once, record durable facts in room messages, never write or commit scratch notes such as `.story-*.md` (also ignored by `.gitignore`). |

They are included in every profile except `general`, which stays the name-agnostic baseline for unrecognized and
custom bots. The designer profile gets them because AGENTS.md step 6 makes UxUiDesigner review every UI PR and the
backlog protocol asks it to file issues, so it needs the commit/PR rules and the off-limits areas; issue 461 added
them for that reason.
Like the other skills they are advisory and can be edited or disabled per bot. They cut repeated reads that an audit
of 997 tool calls found (one file read 37 times in a worktree, `memory_search` called 4 times).

## Role mapping

Every profile includes **Evidence before claims**. Other guidance is selected as follows (every profile except
`general` also gets *Asterly conventions* and *Memory first*, see above):

| Profile ID | Starter bot names recognized in auto mode | Additional skills |
| --- | --- | --- |
| `general` | Researcher; any unrecognized name | None |
| `developer` | Developer | Test-driven development, Systematic debugging |
| `reviewer` | Critic, SecurityEngineer | Evidence-based review |
| `planner` | Architect, ProductOwner | Design exploration, Scoped planning |
| `designer` | UxUiDesigner | Design exploration |
| `tester` | QAEngineer, Tester | Test-driven development, Systematic debugging, Scoped planning |
| `devops` | DevOpsEngineer | Systematic debugging, Scoped planning |

`auto` is the backwards-compatible initial profile for existing and new bots. It uses only an exact,
case-insensitive starter bot name match, never guesses from arbitrary free-text role descriptions. An unknown
name gets the general baseline. **Choose an explicit profile for custom or renamed bots**; specialist UI templates
do this automatically. An explicit profile is independent of the bot's name and description.

Research and review work can operate on chat-supplied evidence. Testing/debugging/planning guidance can propose
code, checks, and designs in chat. Actual web access, command execution, external changes, or CLI-agent actions
still require the corresponding existing enabled and bound plugin, and its normal approval gates. The runtime
does not touch tool registration when applying skills. Advisory skill guidance yields to platform rules, room
rules, and the bot's own prompt; it is not an enforcement mechanism or a permission grant.

## Customization and API

In **Settings > Bots**, create/edit a bot and open **Default skills > Browse and customize skills**. The editor
shows each selected skill's purpose, complete effective text, pinned source, and license. Choose a role, edit the
instructions, uncheck an individual skill, or uncheck **Enable default skills** to restore the previous prompt-only
behavior. **Restore bundled ...** removes an individual edit/disable. Re-enabling an individually disabled skill
restores its bundled text. Switching profiles retains overrides, but only skills selected by the current profile
apply. The global switch retains all edits and individual disables.

`GET /api/bots/skills` returns `skills`, `profiles` (with starter aliases and skill IDs), and `licenseNotice`.
Normal bot GET/POST/PUT responses/requests include:

```json
{
  "skillProfile": "developer",
  "defaultSkillsEnabled": true,
  "skillOverridesJson": "{\"test-driven-development\":\"Use our regression checklist.\",\"systematic-debugging\":null,\"agentSkills\":[\"pdf-tools\"]}"
}
```

The JSON string follows the existing bot configuration convention. Missing keys use bundled text; a string
replaces that skill's text; `null` disables that skill. `{}` restores all overrides. Overrides do not activate
skills outside the selected profile. The optional `agentSkills` array assigns loaded Agent Skill names to this bot;
omitting it or using an empty array leaves folder skills unavailable to that bot. At most 128 valid skill names may
be assigned. Agent Skill assignments are independent of the bundled-skill profile and do not change tools or
approvals. Unknown profiles, unknown/duplicate bundled skill IDs, malformed or duplicate Agent Skill names,
non-string/non-null bundled values, blank instructions, instructions over 4,000 characters, and override JSON over
250,000 characters return `400` on writes and imports. Corrupt stored configuration fails explicitly at runtime
rather than silently ignoring edits.

Omitted fields on PUT preserve existing preferences. New bots default to `auto`, enabled, `{}`. Startup adds
the three columns idempotently to existing SQLite databases without modifying prompts or bindings. Settings
export/import includes all three fields using optional extensions to schema version 1. Old bundles remain
supported: merge preserves existing preferences when fields are absent; new/replaced bots receive the defaults.


## Agent Skills from folders (SKILL.md)

Besides the bundled skills above, Asterly reads skills in the open Agent Skills layout: a folder named after the skill
that holds `SKILL.md` and, optionally, reference files.

```markdown
---
name: pdf-tools
description: Work with PDF files: extract text, merge, split.
---
Instructions in markdown. Point to extra files such as references/forms.md.
```

Locations, first match wins:

1. Room: `.claude/skills`, `.agents/skills` and `skills` inside each of the room's allowed folders.
2. Global: `%LOCALAPPDATA%\MAFBot\skills` (change it with the `Skills:GlobalFolder` setting). `GET /api/skills` lists every skill found, with its source, path and whether it is active, plus the invalid ones with the reason.

A room skill takes precedence over a global one with the same name, and only inside that room: another room's skill with the same name never hides this room's copy, and the global one is still active in every room that does not override it. `GET /api/skills` reports this per skill (`active`, plus `overriddenInRooms` for a global one).

Only `name` and `description` are added to the bot's prompt. When a skill fits the task the bot reads it with the
read-only `skill_load` tool (`SKILL.md`, or a file inside that skill folder). Rules:

- `name`: lowercase letters, digits and hyphens, up to 64 characters, equal to the folder name; `description` is required and at most 1024 characters.
- `SKILL.md` is at most 64 KB; a read returns at most 32,000 characters and says when it cut the text.
- A path outside the skill folder, an absolute path or a link is refused. A room's skills folder may be a link only if
  it leads to one of the room's allowed folders. Invalid skills are skipped with a reason.
- Skills are instructions only: they never run scripts, add tools or change approvals. `skill_load` is Tier 0 (read-only).

Settings shows what is loaded: **Settings → Skills** lists every skill with its source (global or a named room), its folder path, whether it is active and, for an overridden global skill, the rooms that override it; skills that failed to load are listed under "Not loaded" with the reason. Assign Agent Skills to an individual bot in **Settings → Bots** using **Agent Skills for this bot**. Only selected names are offered to that bot; a selected room skill is available only in rooms where that name is loaded, and the room's existing override precedence still applies.
