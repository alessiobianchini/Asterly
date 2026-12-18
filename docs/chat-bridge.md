# Telegram chat bridge

Asterly can connect to Telegram with an outbound-only bot. It polls Telegram's Bot API from the local app; it
does not open an inbound network port or expose the web UI.

## Setup

1. Create a Telegram bot with BotFather and keep its token private.
2. In **Settings > General**, enable the Telegram bridge and save the token.
3. Select a bound room and enter allowed Telegram chat IDs.
4. Create a pairing code and send `/pair <code>` from Telegram. The code expires after 10 minutes.

The token is encrypted at rest and masked in Settings and support output. Only configured chat IDs are served. The
token is sent in the Telegram Bot API URL path, so the HTTP client has request logging disabled and bridge error
logging omits exception messages and request URLs at every log level.

The bridge's read controls (`/status`, `/stop` and notifications) are separate from room-run access. **Allow
Telegram messages to start room runs** is off by default. When enabled, an allowlisted chat can drive the bots of
the bound room with every tool those bots have, including under Turbo Mode. There is no Telegram command to approve
a tool call. Bind a room whose bots have read-only tools if you enable write access.

## Commands

- `/status` reports the bound room and active-run state.
- `/stop` stops the active run in the bound room.
- `/room <name>` switches to another active, non-direct room.
- `/pair <code>` adds the Telegram chat to the allowlist.

Other commands and plain unallowlisted messages are ignored. The bridge does not expose shell, file, or arbitrary
tool commands. Plain allowed messages use the normal room run path, including the one-run-per-room guard, only when
write access is enabled.

## Replies and failures

Bot final replies and selected notifications are sent from this machine to Telegram in provider-sized pieces.
Tool-call noise is omitted; pending approvals and failed runs point the user back to Asterly, and replies that start
with `NEEDS-USER:` are sent as human-action notifications. Telegram redaction masks known secrets only; it is not a
general data-loss-prevention filter. Anything sent is disclosed to Telegram, so review room content and tools before
enabling this integration. Telegram connection failures use backoff and are logged once at outage start and recovery.
