# Brand guide

How to name, describe and show Asterly. Use it for the repository page, release notes, talks and anything else that
carries the name. Product facts come from [Concepts](concepts.md) and
[Architecture and security](architecture-security.md); the statements below stay inside them.

## Name

- Write **Asterly**: one word, capital A, lower case after. Never `ASTERLY`, `AsterLy` or `Aster.ly`.
- **MAFBot** is the former name. It stays only where [decision 0012](decisions/0012-product-name-asterly.md) keeps it
  (the data folder, the database file and a few stored identifiers). Do not use it in new text.
- The bots are "bots", a conversation space is a "room", a model connection is an "LLM endpoint".

## Descriptions

One line (59 characters):

> Multi-agent rooms with human approval, on your own machine.

About 50 words:

> Asterly is a self-hosted Windows desktop app for multi-agent chat rooms. Bots have roles, use tools through plugins
> and MCP, and ask a person before risky actions. Every approval and tool call goes into an audit log. You connect
> your own LLM endpoint, and conversations are stored on your machine. MIT licensed.

## Positioning

- For people who want several LLM bots to work together on a task and keep a hand on the controls.
- It runs on one Windows machine for one trusted local user ([decision 0013](decisions/0013-identity-model-single-local-user.md)).
  There is no hosted service, no account to create and no team or multi-user mode.
- Three claims, each backed by the docs: **roles** (bots with their own prompts, models and skills), **approval**
  (a person decides on risky calls, with an audit trail) and **bring your own model** (any endpoint you configure).

## Tone of voice

Plain, specific, calm. Say what the app does and how you can check it. Short sentences, active voice, concrete
nouns. No hype words, no superlatives, no promises about the future. If a feature has a limit, state the limit.

## Words to avoid

Do not use these about Asterly, in any language: **enterprise-grade**, **compliant**, **certified**,
**secure by design**. Also avoid "military-grade", "bulletproof", "zero risk", "SSO", "RBAC" and "team workspace"
as claims. The audit log exports records for review; it does not make anyone compliant with a standard. Invented
customers, numbers, quotes and awards are never used.

## Logo

| File | Use |
|---|---|
| `src/asterly-web/public/brand-mark.svg` | The mark alone: app icon, favicon, avatars. |
| [`docs/assets/logo-wordmark-light.svg`](assets/logo-wordmark-light.svg) | Mark plus name on light backgrounds. |
| [`docs/assets/logo-wordmark-dark.svg`](assets/logo-wordmark-dark.svg) | Mark plus name on dark backgrounds (adds a thin indigo ring so the tile stays visible). |

- **Clear space:** keep at least one quarter of the mark's height free on every side (16 units of the 64-unit mark).
- **Minimum size:** 16 px for the mark alone, 96 px wide for the lockup.
- The lettering in the two lockups is drawn as paths (rounded strokes), so it renders the same everywhere and needs no
  font. It is not a typeface; do not retype the name to imitate it, use the files.
- Do not recolour the mark, rotate it, add effects, stretch it, change the node layout or put it on a busy picture.
- Do not put the light wordmark on a dark background or the reverse.

## Palette

The mark colours, and the indigo the interface uses as its primary colour (`src/asterly-web/src/index.css`).
Contrast ratios are WCAG 2.x, computed from the hex values.

| Role | Hex | Contrast |
|---|---|---|
| Mark tile, wordmark on light | `#24234f` | 14.7:1 on white |
| Mark cyan (nodes) | `#67e8f9` | 10.1:1 on `#24234f` |
| Mark light cyan (edges) | `#a5f3fc` | 11.8:1 on `#24234f` |
| Mark lavender | `#c4b5fd` | 8.0:1 on `#24234f` |
| Centre, text on tile | `#ffffff` | 14.7:1 on `#24234f` |
| UI brand 600 (`--maf-brand-600`) | `#4f46e5` | 6.3:1 with white text, 6.3:1 on white |
| UI brand 700 (links, focus, `--maf-brand-700`) | `#4338ca` | 7.9:1 on white |
| Ink (`--maf-ink`) | `#0f172a` | 17.9:1 on white |
| Muted ink (`--maf-ink-muted`) | `#475569` | 7.6:1 on white |
| Wordmark on dark | `#f1f5f9` | 13.4:1 on `#24234f`, 16.3:1 on `#0f172a` |

The primary buttons in the app use the Tailwind indigo 600 (about `#4f39f6`, 6.5:1 with white text). On a very dark
page such as `#0d1117` the tile alone has only 1.3:1, which is why the dark lockup carries a ring (`#6366f1`, 4.2:1
there).

## Typography

The app sets no web font. It uses the Tailwind default stacks, so on Windows the interface renders in **Segoe UI**
(`system-ui`) and code in the monospace stack (Cascadia or Consolas). Use the same in documents and slides.
Segoe UI is a Microsoft font that ships with Windows; it is not redistributed with Asterly, so it is not embedded
in any asset. The tagline in `social-preview.svg` names Segoe UI first and falls back to Helvetica Neue, Arial and
the generic sans-serif; `social-preview.png` was rendered on Windows with Segoe UI. Re-render the PNG from the SVG
when the text changes.

## Dos and don'ts

- Do show real screenshots of the running app, with neutral demo data. Do say "on your machine" and "bring your own
  LLM endpoint". Do link to the docs for any claim about approvals or the audit log.
- Do not show a shared server, team accounts, user lists or cloud sync: Asterly has none.
- Do not claim support for a model provider, plugin or platform the docs do not list. Windows is the supported system.
- Do not present screenshot conversations as customer usage. The ones here are scripted demo data.

## Assets

| File | Size | What it is |
|---|---|---|
| `assets/logo-wordmark-light.svg`, `assets/logo-wordmark-dark.svg` | vector | Lockups. |
| `assets/social-preview.png` | 1280 x 640 | GitHub social preview and link card. Source: `assets/social-preview.svg`. |
| `assets/screenshot-chat.png` | 1440 x 1400 | A room with four role bots and a pending approval. |
| `assets/screenshot-settings.png` | 1440 x 1000 | Settings, Bots tab: per-bot approval policy. |
| `src/asterly-web/public/icon-192.png`, `icon-512.png` | 192, 512 | App and PWA icons. |
| `src/Asterly.Desktop/Assets/asterly.ico` | 16 to 256 | Tray and executable icon. |

The screenshots are captured from the real web app by `src/asterly-web/e2e/brand-capture.mjs`, which starts its own
API on a temporary SQLite database with a scripted local LLM stub (see the comment at the top of the script). The
replies in them are scripted; the layout, approval card and settings are the real interface.

## GitHub "About"

Description (at most 350 characters, this one is 242):

> Self-hosted Windows app for multi-agent chat rooms. LLM bots with roles, tools through plugins and MCP, human approval of risky actions, an audit log, and your own LLM endpoint. .NET 11, SQLite, React 19. MIT licensed, one trusted local user.

Topics:

`multi-agent` `llm` `ai-agents` `chatbot` `human-in-the-loop` `mcp` `model-context-protocol` `self-hosted`
`windows` `desktop-app` `dotnet` `react` `sqlite` `audit-log` `ollama`

Upload `assets/social-preview.png` under Settings, General, Social preview (a repository owner action).
