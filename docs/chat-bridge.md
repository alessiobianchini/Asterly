# Telegram chat bridge

Asterly can connect to Telegram with an outbound-only bot. It polls Telegram's Bot API from the local app; it
does not open an inbound network port or expose the web UI.

## Setup

1. Create a Telegram bot with BotFather and keep its token private.
2. In **Settings > General**, enable the Telegram bridge and save the token.
3. Select a bound room and enter allowed Telegram chat IDs.
4. Create a pairing code and send `/pair <code>` from Telegram. The code expires after 10 minutes.

The token is encrypted at rest and masked in Settings and support output. Only configured chat IDs are served.

## Commands

- `/status` reports the bound room and active-run state.
- `/stop` stops the active run in the bound room.
- `/room <name>` switches to another active, non-direct room.
- `/pair <code>` adds the Telegram chat to the allowlist.

Other commands and plain unallowlisted messages are ignored. The bridge does not expose shell, file, or arbitrary
tool commands. Plain allowed messages use the normal room run path, including the one-run-per-room guard.

## Replies and failures

Bot final replies are sent to Telegram in provider-sized pieces. Tool-call noise is omitted, and replies that start
with `NEEDS-USER:` are sent as human-action notifications. Telegram connection failures use backoff and are logged
once at outage start and recovery.
