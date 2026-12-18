# Troubleshooting

Each entry gives the message, the cause and the fix. The source of the message is named so it can be checked.

## "Authentication required" (HTTP 401) or the "Sign-in required" screen

Cause: the browser's session cookie is no longer valid: it expired, the API restarted (sessions are held in memory),
the access token was rotated, you signed out, or you opened the address from another browser.
Source: `src/Asterly.Api/Security/AccessControl.cs`.

Fix: open Asterly from the tray icon, which signs you in automatically. Or paste the access token on the sign-in
screen: it is the `access-token` file in the keys folder, and the screen names that folder.

## "Sign-in from another machine requires HTTPS"

Cause: the sign-in form was posted over plain `http://` from a machine other than the one running Asterly. The token is
never accepted in clear text from another machine.
Fix: reach Asterly through HTTPS, see [Remote access](configuration.md#remote-access).

## GitHub tools return HTTP 401

Cause: the GitHub plugin token is missing, expired, revoked, or not authorized for the configured repository.
Source: `src/Asterly.Api/Plugins/GitHubPluginProvider.cs`, `tests/Asterly.Api.Tests/GitHubPullRequestToolsTests.cs`.

Fix: open **Settings > Plugins & MCP**, edit the GitHub plugin, replace the `token` value, and keep `owner` and `repo`
for the repository the bot should access. A fine-grained token needs read access to the resources used by the selected
tools and write access only for issue comments or issue creation. The GitHub tool layer redacts credential text from
responses. If a 401 remains, create a new token or rotate the existing credential rather than changing the repository
name.

## "Room is busy: a run is already in progress" (HTTP 409)

Cause: a room runs one turn sequence at a time, and one is already active, possibly in another tab.
Source: `src/Asterly.Api/Endpoints/ChatAguiEndpoints.cs`.
Fix: wait, or stop the run. Sending with replace cancels the active run and starts the new one.

## HTTP 400 "System message must be at the beginning"

Cause: some OpenAI-compatible endpoints reject a system message that is not first. Asterly merges every system message
into one leading message before it calls the endpoint (`SingleSystemMessageChatClient`), so this error points to an
endpoint that is not reached through that path, or to an old build.
Fix: update Asterly, then check the endpoint kind in Settings > LLM Endpoints.

## A terminal command is refused

Cause: `terminal_exec` only runs commands its read-only classifier accepts: each command in a pipeline must start with
a recognized inspection command, and redirection, substitution, script blocks, unknown commands and write options are
refused. See the local terminal section of [Architecture and security](architecture-security.md#local-terminal).
Fix: use a read-only form of the command, or have a human approve the critical variant (`terminal_exec_critical`).

## The LLM endpoint is unreachable

Cause: the endpoint is down or behind a VPN that dropped. Asterly retries and then stops the run with a visible
error in the room; the stored error row has a Retry button.
Fix: restore the connection and use Retry. Retry counts and timeouts are in [Resilience](resilience.md).
