# Asterly documentation

Short pages, each naming the file or endpoint it comes from. The pages below are the wiki; the in-app Wiki (project
knowledge for the bots) is a different feature.

## Where to start

| You are | Start with |
|---|---|
| A new user | [Project README](../README.md): what Asterly is, the Windows build and the first run. Then [Troubleshooting](troubleshooting.md) if something does not answer. |
| An operator | [Administrator guide](admin-guide.md) for install, upgrades and uninstall, then [Configuration](configuration.md), [Resilience](resilience.md), [Architecture and security](architecture-security.md), and the release and signing notes in the [README](../README.md#release-signing-and-update-verification). |
| A contributor | [Room rules](room-rules.md) for how the bots work, [Default skills](default-skills.md), the [decision notes](decisions/README.md) and [AGENTS.md](../AGENTS.md). |

## Pages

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
- [Decision notes](decisions/README.md): why non-obvious choices were made.

## Keeping it accurate

- A behavior change updates the matching page in the same pull request.
- A test (`DocsLinksTests`) fails the build on a broken relative link and on a page that is not listed above.
- Not covered yet: a step-by-step quick start. The install / update / data folder / backup material is in the
  [Administrator guide](admin-guide.md); the [README](../README.md) remains the source for what Asterly is.
