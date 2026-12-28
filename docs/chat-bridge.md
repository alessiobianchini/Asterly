# Telegram chat bridge

Asterly can connect to Telegram with an outbound-only bot. It polls Telegram's Bot API from the local app; it
does not open an inbound network port or expose the web UI.

## Setup

1. Create a Telegram bot with BotFather and keep its token private.
2. In **Settings > General**, enable the Telegram bridge and save the token.
3. Select a bound room, optionally select rooms available to `/room`, and enter allowed private Telegram chat IDs.
4. Create a pairing code and send `/pair <code>` in a private Telegram chat. The code expires after 10 minutes.

The token is encrypted at rest and masked in Settings and support output. Only private chats with configured IDs
are served; groups and channels are ignored even when configured. The token is sent in the Telegram Bot API URL
path, so the HTTP client has request logging disabled and bridge error
logging omits exception messages and request URLs at every log level.

The bridge's read controls (`/status`, `/stop` and notifications) are separate from room-run access. **Allow
Telegram messages to start room runs** is off by default. When enabled, an allowlisted chat can drive the bots of
the bound room with every tool those bots have, including under Turbo Mode. There is no Telegram command to approve
a tool call. Bind a room whose bots have read-only tools if you enable write access.

## Editing the allowlist

The field and pairing are two routes to the same list, and only pairing is automatic. `/pair <code>` adds the chat's
ID on the server; the form sends its typed list only when you changed it, so an untouched field cannot overwrite a chat
that paired after the page loaded (`src/asterly-web/src/components/settings/SettingsGeneralTab.tsx:142-146`). Every
save also carries a hash of the list it was edited from, and a save that writes a list is rejected when that hash no
longer matches the server's, so a stale edit is detected instead of silently deleting a chat
(`src/Asterly.Api/Endpoints/ChatBridgeEndpoints.cs:96-101`, issue 977). Reordering IDs is not a conflict: the hash is
computed over the sorted list (`ChatBridgeEndpoints.cs:173-177`).

When that check fires the save returns HTTP 409 with "A chat paired since this form was loaded, so the chat-ID list was
not overwritten. Reload the list and apply your change again." The form then reloads the server's list into the field
and shows your unsaved list beside it as "Your list was not saved. It was: … — add what you wanted on top of the
reloaded IDs and save again." Nothing was written, so the fix is to re-apply your change on the fresh list
(`SettingsGeneralTab.tsx:155-172`).

A chat that paired while the form was open appears in the field only after **Save bridge** or a reload; the field's own
hint says so (`SettingsGeneralTab.tsx:322`).

## Commands

- `/status` reports the bound room and active-run state.
- `/stop` stops the active run in the bound room.
- `/room <name>` switches to an active, non-direct room in the allowed-rooms list. The bound room is also allowed
  when the list is nonempty; an empty list disables switching.
- `/pair <code>` adds the private Telegram chat to the allowlist.

Other commands and plain unallowlisted messages are ignored. The bridge does not expose shell, file, or arbitrary
tool commands. Plain allowed messages use the normal room run path, including the one-run-per-room guard, only when
write access is enabled.

The bridge persists the last processed Telegram update ID in its existing AppSettings JSON and resumes after that
ID on restart. Updates more than five minutes old, or without a message date, are acknowledged without execution.
Changing the bot token resets the stored ID. A crash before an update is recorded can cause a recent update to be
retried, so this is not an exactly-once delivery guarantee.

Room runs started from Telegram, `/stop`, `/room`, and successful pairing write audit entries with source
`Telegram` and the chat ID, not the message text or bot token. Refused commands and failed pairing attempts are
also audited, limited to one refusal entry per chat per hour.

## Replies and failures

Bot final replies and selected notifications are sent from this machine to Telegram in provider-sized pieces.
Tool-call noise is omitted; pending approvals and failed runs point the user back to Asterly, and replies that start
with `NEEDS-USER:` are sent as human-action notifications. Telegram redaction masks known secrets only; it is not a
general data-loss-prevention filter. Anything sent is disclosed to Telegram, so review room content and tools before
enabling this integration. Telegram connection failures use backoff and are logged once at outage start and recovery.
