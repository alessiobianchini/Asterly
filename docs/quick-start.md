# Quick start

Follow these steps on one Windows computer. Asterly is a single-user desktop app: the first person signed in owns full
access to the installation (`docs/decisions/0013-identity-model-single-local-user.md`).

An empty chat shows a **Set up Asterly** checklist with the steps below and whether each is done. The seeded default
endpoint has no API key and does not count as done until you add a key or configure your own endpoint. The checklist
disappears once an endpoint, a bot and a room exist.

## 1. Install and start Asterly

Download `Asterly-Setup.exe` from the current release and run it. By default, the installer is per-user and does not
require administrator rights. Managed fleets can use the optional elevated `/ALLUSERS` mode; see the
[administrator guide](admin-guide.md#install). Setup starts Asterly after installation and adds an optional Windows
startup entry (`installer/Asterly.iss`).

Open Asterly from the tray icon. It opens the local web client and signs this Windows user in automatically.
The default loopback address is `http://127.0.0.1:5288`; the API and browser data stay on this machine unless remote
access is explicitly enabled (`src/Asterly.Desktop/Program.cs`, `src/Asterly.Api/appsettings.json`,
[architecture and security](architecture-security.md)).

## 2. Add an LLM endpoint

Open **Settings > LLM Endpoints**, then **New Endpoint**.

Choose a provider, enter an endpoint name and model ID, and set the provider's Base URL. If the provider requires it,
enter the API key. Ollama and a local OpenAI-compatible server may not require a key.

Save the endpoint and make it the default if the form offers that choice. Provider names and form fields come from
`src/asterly-web/src/components/settings/EndpointsSettingsTab.tsx`; provider behavior and supported models are in
the [project README](../README.md#supported-llm-providers).

## 3. Create a bot

Open **Settings > Bots**, then **New Bot**. Choose a name and a role; select the endpoint you just created or leave
the bot on the room default. Start with the default `CriticalOnly` approval policy, which allows replies and requires
approval for tools according to their risk tier.

The fields and default behavior are implemented in
`src/asterly-web/src/components/settings/BotsSettingsTab.tsx` and
[`APPROVAL_CLASSIFICATION.md`](../APPROVAL_CLASSIFICATION.md).

## 4. Create a room

Open **Settings > Rooms**, then **New Room**. Enter a unique room name and enable the bot(s) you created in
**Assigned Bots**. Save the room, then open it from the sidebar.

The room form and routing behavior come from
`src/asterly-web/src/components/settings/RoomsSettingsTab.tsx` and
`src/Asterly.Api/Endpoints/RoomsEndpoints.cs`.

## 5. Send the first message

Type a short request that needs no external action, such as "Reply with a short introduction and list your role." Send
it to one bot with `@BotName`, or leave the room for normal routing. If an approval appears, inspect it before
allowing a tool call.

When the reply arrives, the room is working. Use the chat header menu for run controls and Turbo Mode; Turbo Mode
disables approvals for tool calls, so enable it only in a room you trust
([Turbo Mode](architecture-security.md#turbo-mode-and-audit-log)).

## Where to go next

- Installation, data folders, backup and uninstall: [Administrator guide](admin-guide.md).
- Every setting: [Configuration](configuration.md).
- Human approval and security boundaries: [Architecture and security](architecture-security.md).
- Failed sign-in or model call: [Troubleshooting](troubleshooting.md).
