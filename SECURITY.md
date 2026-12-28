# Security policy

## Supported versions

Only the [latest release](https://github.com/alessiobianchini/Asterly/releases/latest) receives security fixes. If
you run an older version, update first and check whether the problem is still there.

## Reporting a vulnerability

Please report vulnerabilities privately. Do not open a public issue, pull request or discussion for them.

Use GitHub's private advisory form:
<https://github.com/alessiobianchini/Asterly/security/advisories/new>

Only the maintainers can see what you submit there.

### What to include

- The Asterly version and the Windows version.
- What the problem is and what an attacker gains from it.
- Steps to reproduce, or a short proof of concept.
- Whether it needs a particular setting, such as remote access, Turbo Mode, a plugin or an MCP server.
- Any logs or screenshots, with secrets removed.

### What happens next

This is a small project. We read every report and answer on a best-effort basis. We do not promise a response time or
a fix date. We will tell you when we have confirmed or rejected the report and, if it is confirmed, when a fixed
release is out. We are happy to credit you in the release notes if you want that.

## Scope

In scope:

- The Asterly application: the tray host, the local API, the web UI, the database and the key storage.
- The auto-updater and the release assets: download verification, `SHA256SUMS`, signature checks, the installer.
- The plugins that ship with Asterly: GitHub, Jira, Azure DevOps, SQL (read-only), web search, local terminal,
  CLI agent, notifier and MCP, including the approval tiers and the terminal command classifier.
- The Telegram chat bridge.

Out of scope:

- Findings that need an attacker who already controls the Windows account that runs Asterly. Asterly supports one
  trusted local user per install ([decision 0013](docs/decisions/0013-identity-model-single-local-user.md)). The
  absence of SSO, roles or per-person attribution is a documented limit, not a vulnerability.
- Anything that happens in a room with Turbo Mode on. Turbo Mode runs every tool call without approval by design
  ([decision 0008](docs/decisions/0008-turbo-mode-full-permissions.md)).
- Behavior of a third-party MCP server, LLM provider or other service Asterly connects to. Report those to their
  owners.
- The SmartScreen warning on the installer. Releases are signed with a self-signed certificate, which is documented
  in [Releasing](docs/releasing.md#release-signing-and-update-verification).
- Denial of service against your own local install, and findings from automated scanners with no demonstrated impact.

For how Asterly is meant to defend itself, see the [threat model](docs/threat-model.md).

## Bounty

There is no bug bounty program.
