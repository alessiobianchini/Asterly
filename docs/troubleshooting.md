# Troubleshooting

Each entry gives the message, the cause and the fix. The source of the message is named so it can be checked.

## "Database recovery required"

Cause: SQLite's startup `quick_check` found an integrity problem. Asterly skips schema upgrades and writes, keeps the
database untouched, and starts in read-only recovery mode.
Fix: open `/api/system/recovery` while signed in to see the newest available backup. Stop Asterly before restoring:
copy the database to a safe location, then follow [backup and restore](architecture-security.md#backup-and-restore).
Asterly never restores a backup automatically. If no backup is listed, preserve the database and contact support.

## The system doctor reports low database disk space

Cause: the database drive has less free space than `SystemDoctor:LowDiskSpaceThresholdBytes` (1 GiB by default).
SQLite writes, WAL checkpoints and new backups may fail when the drive is full.
Fix: free disk space or move the database to a drive with more room. The warning clears when free space reaches the
configured threshold; set the threshold to `0` to disable this check.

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

## Settings, the theme or test badges look reset after a restart

Cause: the UI remembers theme, drafts and connection-test verdicts in browser storage, which belongs to an origin
including its port. Asterly prefers port 5288, falls back to the port the last launch served on, and only then to an
ephemeral one; that last case starts the app in a fresh, empty storage namespace.
Source: `src/Asterly.Desktop/WebOriginResolver.cs:42-63` (the choice), `src/Asterly.Desktop/Program.cs:37` (where the
remembered port lives).

Confirm it: the tray balloon reads "Asterly started on a different address — Running at … Browser-stored settings will
look reset - restart Asterly once the other program is closed", and `desktop.log` gets the matching line "Web UI origin
moved to port … because no remembered port was free". A launch that reused the remembered port logs a line and
deliberately stays quiet in the tray, because nothing moved for that user.
Source: `src/Asterly.Desktop/WebOriginResolver.cs:70-126`, `src/Asterly.Desktop/TrayApplicationContext.cs:236-264`.

Fix: close the program holding 5288 and restart Asterly; the storage is untouched and reappears at the original
address. The file the next launch tries is `%LocalAppData%\MAFBot\preferred-port.txt`, listed under
[Administrator guide: Where data lives](admin-guide.md#where-data-lives).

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

## "Untrusted mount point" (os error 448) in a bot's terminal

Cause: an installer up to 1.18.1 starts Asterly with a Windows protection, RedirectionGuard, that every program Asterly
starts inherits. It refuses to follow junctions created without administrator rights, which pnpm's default
`node_modules` layout and some linked folders use.
Fix: exit Asterly from the tray icon and start it again from the Start menu, or sign out of Windows and in again. Exit
stops the bots' runs in progress. Source: [issue 1029](https://github.com/alessiobianchini/Asterly/issues/1029).

## The LLM endpoint is unreachable

Cause: the endpoint is down or behind a VPN that dropped. Asterly retries and then stops the run with a visible
error in the room; the stored error row has a Retry button.
Fix: restore the connection and use Retry. Retry counts and timeouts are in [Resilience](resilience.md).

## HTTP 407 "Proxy Authentication Required"

Cause: the network's outbound proxy requires authentication or the configured proxy URL is incorrect.
Fix: on Windows, Asterly uses the current Windows identity for proxy authentication by default. To specify a proxy,
set `Network:Proxy:Url` (or `Network__Proxy__Url`) to its HTTP or HTTPS URL. Set
`Network:Proxy:UseDefaultCredentials=false` to disable integrated proxy credentials. Without an explicit URL,
Asterly uses the system proxy settings, including PAC where the platform supports it. Credentials are sent only to
the proxy, not to the origin server.
