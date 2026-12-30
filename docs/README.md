# Asterly documentation

Short pages, each naming the file or endpoint it comes from. The pages below are the wiki; the in-app Wiki (project
knowledge for the bots) is a different feature.

## Where to start

| You are | Start with |
|---|---|
| A new user | [Quick start](quick-start.md) for the first working room, then [How it works](how-it-works.md) for what happens inside a turn. Use [Troubleshooting](troubleshooting.md) if something does not answer. |
| An operator | [Administrator guide](admin-guide.md) for install, upgrades and uninstall, then [Configuration](configuration.md), [Resilience](resilience.md), [Architecture and security](architecture-security.md), and the release and signing notes in [Releasing](releasing.md). |
| A contributor | [Development](development.md) and [CONTRIBUTING.md](../CONTRIBUTING.md), then [Room rules](room-rules.md) for how the bots work, [Default skills](default-skills.md), the [decision notes](decisions/README.md) and [AGENTS.md](../AGENTS.md). |

## Pages

- [Quick start](quick-start.md): install Asterly, add a model endpoint, create a bot and room, and send the first message.
- [How it works](how-it-works.md): one chat turn end to end — routing, tool calls, approvals, limits and where the data goes.
- [Concepts](concepts.md): bots, rooms, endpoints, plugins, skills, rules, Turbo Mode and permissions.
- [Operations](operations.md): diagnostics, support bundles, observability, release checks and backup/restore entry points.
- [Administrator guide](admin-guide.md): system requirements, silent install, where settings and data live, upgrades, uninstall, and moving a machine.
- [Configuration](configuration.md): every application setting, room automation, memory compaction, the GitHub and CLI plugins, the token budget and remote access.
- [Telegram chat bridge](chat-bridge.md): outbound-only Telegram setup, pairing, allowlisting, commands and reply behavior.
- [Resilience](resilience.md): LLM and plugin retries, timeouts, unexpected exits and the watchdog.
- [Architecture and security](architecture-security.md): components, the security model, approvals, the local terminal, Turbo Mode and the audit log, backup and restore.
- [Threat model](threat-model.md): the trust boundaries, what crosses them, and which control answers which attack.
- [Room rules](room-rules.md): where the rules go, who can change them, token cost, prompt injection and software-development rooms.
- [Default skills](default-skills.md): the bundled skills, role profiles, and Agent Skills loaded from folders (`SKILL.md`).
- [Troubleshooting](troubleshooting.md): the errors users actually hit, with cause and fix.
- [Performance](performance.md): the long-chat baseline, what each measurement covers and how to re-run it.
- [Development](development.md): repository layout, prerequisites, running from source, verification and CI.
- [Releasing](releasing.md): the release workflow, signing, and how the updater verifies a download.
- [Code signing policy](code-signing-policy.md): who may sign a release, what is signed, and the privacy statement.
- [Decision notes](decisions/README.md): why non-obvious choices were made.
- [Brand guide](brand.md): name, descriptions, tone, logo usage, palette, typography and the image assets.

## Evaluating Asterly

- [Enterprise evaluation](enterprise.md): who it fits, the controls and how to verify them, known gaps, a pilot checklist and the support model.
- [Security questionnaire](security-questionnaire.md): answers to the questions vendor reviews usually ask, each with its evidence.
- [Data handling](data-handling.md): what is stored, for how long, how to delete it, and what leaves the machine.

## Keeping it accurate

- A behavior change updates the matching page in the same pull request.
- A test (`DocsLinksTests`) fails the build on a broken relative link and on a page that is not listed above.
