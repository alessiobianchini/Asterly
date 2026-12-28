# Concepts

The main concepts are implemented in the API and React client. This page gives short definitions; detailed behavior
links to the source of truth instead of repeating it.

## Bots

A bot is a named participant with a model endpoint, system prompt, approval policy, enabled plugins and optional
skills. Bots are configured under **Settings > Bots**
(`src/asterly-web/src/components/settings/BotsSettingsTab.tsx`,
`src/Asterly.Api/Endpoints/BotsEndpoints.cs`). See [Default skills](default-skills.md) for role profiles and
customized prompt instructions.

## Rooms

A room is a conversation and orchestration boundary. It assigns bots, routing context, allowed folders, memory,
automation and limits. Create or edit rooms under **Settings > Rooms** or open one from the sidebar
(`src/asterly-web/src/components/settings/RoomsSettingsTab.tsx`,
`src/Asterly.Api/Endpoints/RoomsEndpoints.cs`). Rules and routing conventions live in
[Room rules](room-rules.md).

## LLM endpoints

An LLM endpoint is a provider connection with a Base URL, model, optional credentials and optional token limit.
Configure it under **Settings > LLM Endpoints**
(`src/asterly-web/src/components/settings/EndpointsSettingsTab.tsx`,
`src/Asterly.Api/Endpoints/LlmEndpointsApi.cs`). Supported providers are listed in
[the project README](../README.md#supported-llm-providers). Credential and budget rules are in
[Configuration](configuration.md).

## Plugins and skills

Plugins expose tools such as GitHub, terminal, SQL, web search or MCP to bots. Configure them under
**Settings > Plugins & MCP** (`src/Asterly.Api/Plugins/`). Skills are prompt guidance only: they do not grant plugin
access or tool permissions. Plugin credentials and tool exposure are documented in
[Configuration](configuration.md) and [Default skills](default-skills.md). The plugin status dot and the **Settings >
LLM Endpoints** `API key rejected` badge can carry the note "Remembered from an earlier visit to this address; re-test
to confirm it.": that verdict comes from browser storage rather than from this visit, so re-run the connection test or
Discover Models to confirm it (`src/asterly-web/src/components/settings/rememberedVerdict.ts:11-12`).

## Room rules

Room rules are Markdown instructions stored with a room. They guide the bots but do not replace application policy:
tool exposure and approvals are computed by Asterly, not by model output
(`src/Asterly.Api/Orchestration/AgentsMdContext.cs`, [Room rules](room-rules.md)).

## Permissions and approvals

Each bot has an approval policy: `None`, `CriticalOnly`, or `Always`. `CriticalOnly` is the default; tool risk and
special provider rules determine which calls require a person
([approval classification](../APPROVAL_CLASSIFICATION.md),
[architecture and security](architecture-security.md#human-approval)).

## Turbo Mode

Turbo Mode is an opt-in room setting for full-permission tool execution. It removes normal tool approval prompts,
although an `Always` bot may still need approval for replies and the terminal keeps path checks
([architecture and security](architecture-security.md#turbo-mode-and-audit-log)).

## Memory and automation

Room memory is a compacted summary of old chat messages. Automation can send heartbeats and watchdog nudges, or
leave `IDLE:` and `NEEDS-USER:` markers for the bots to control the loop
([Configuration: Room automation](configuration.md#room-automation),
[Resilience](resilience.md)).

## Workspace wiki

Open **Wiki** from the chat header to browse and edit Markdown pages. Pages are stored as ordinary `.md` files with
YAML front matter so they can be reviewed and versioned with Git. The desktop app defaults to
`%LocalAppData%\MAFBot\wiki`; other hosts default to `wiki` beneath the API content root. Set `Wiki:RootPath` in
configuration (or the `Wiki__RootPath` environment variable) to choose another relative or absolute directory. Wiki
page paths are validated and confined to that configured root.

Use `[[Page]]` or `[[Page|display text]]` to link pages. The editor offers link suggestions, previews Markdown as you
type, reports backlinks, supports page moves and renames, and warns about orphaned backlinks before deletion.
`Ctrl+P` opens the wiki quick switcher. In chat, include `@wiki` followed by a topic or question to add relevant local
wiki pages to the bots' context (`src/Asterly.Api/Wiki/`, `src/Asterly.Api/Endpoints/WikiEndpoints.cs`).

## Room lifecycle

Rooms can be renamed, archived, restored, and deleted from the sidebar's room-actions menu or **Settings > Rooms**.
Archived rooms keep their messages and configuration, remain available in the sidebar's **Archived** section, and are
included in settings exports. Room names are case-insensitively unique.
