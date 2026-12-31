# Resilience: retries and timeouts

## LLM calls

Settings (`Resilience:*` in `appsettings.json`):

| Key | Default | Meaning |
|---|---|---|
| `ConnectTimeoutSeconds` | 10 | Opening the TCP/TLS connection to the LLM endpoint. |
| `ResponseTimeoutSeconds` | 120 | Waiting for the first streamed update (or for a whole non-streaming answer). |
| `StreamIdleTimeoutSeconds` | 300 | After the first update, waiting for the next one. Paused while a tool runs. |
| `MaxAttempts` | 3 | Attempts per call, including the first; `appsettings.json` ships `5`. |
| `BaseDelayMilliseconds` | 1000 | Base of the exponential backoff (with jitter). |
| `MaxRetryDelaySeconds` | 30 | Longest wait; a longer `Retry-After` fails the call instead of waiting. |

Retried: HTTP 429, 408, 5xx, network errors, timeouts. Not retried: other 4xx (e.g. 401, 404) and unexpected errors.
`Retry-After` is honored. Stop cancels a pending retry immediately.

- **Bot turns** (`GroupChatOrchestrator.StreamWithRetryAsync`): retried only before the first token or tool call of
  the turn's first round. After that a retry could repeat visible text or a tool with side effects, so the turn fails
  with a clear message. An idle stream after the first token is never retried.
- **Speaker selection and memory compaction** (`LlmResilience.GetResponseWithRetryAsync`): no tools, no side effects,
  so every transient failure is retried. Compaction stays within its own `Compaction:TimeoutSeconds` budget (default
  180 seconds) and, if it still fails, the run continues without it.
- The OpenAI SDK's own retry policy is off (`ClientRetryPolicy(0)`): all retries are counted and bounded here.
- Metrics: `asterly.llm.attempts`, `asterly.llm.retries{reason}`, `asterly.llm.timeouts`. Logs carry endpoint name,
  reason and status code only (no prompts, answers or keys).

## Plugin HTTP clients

GitHub, Jira, Azure DevOps, notifier and web search use `IHttpClientFactory` with the standard resilience handler
from ServiceDefaults, with retries disabled for POST/PUT/PATCH/DELETE: writes are never repeated automatically.
Reads (GET) keep the standard policy (10-second attempt timeout, 30-second total).
Connection tests report provider timeouts explicitly.

## MCP servers (known limit)

The MCP HTTP transport (`McpPluginProvider`, `HttpClientTransport`) does **not** use `IHttpClientFactory`; the MCP SDK
creates its own `HttpClient`. It is deliberately not routed through the factory: the standard handler's 30-second
total timeout would cut the long-lived SSE streams MCP uses. What applies instead:

- Timeouts in Asterly: 10 s to list tools, 30 s per tool call (including connecting); the SDK's `ConnectionTimeout`
  defaults to 30 s. A timed-out tool may still have executed on the server; verify its outcome before retrying.
- If a bound MCP server cannot be reached or its tools cannot be listed, the run stops with a named, actionable error
  rather than silently running without those tools. Correct or disable the binding before retrying.
- Asterly never retries an MCP tool call. Per the documentation of the `ModelContextProtocol` SDK, when an SSE stream
  drops the client makes up to 5 consecutive reconnection attempts with `Last-Event-ID` to resume that stream; it is
  documented as resuming, not re-sending the request. This was not verified against a live server.
- MCP tools are approval-gated according to the bot policy and tool classification; Turbo Mode supervises every tool call.
- The Asterly cancellation budgets apply to both HTTP and stdio transports. Automated transport tests exercise HTTP;
  stdio process shutdown on timeout and SSE resume against a live MCP server have not been independently verified.

## Unexpected exits

A tray session that dies without a reason is hard to tell apart from a user who chose **Exit**, so each run records how it
ended in `session-state.txt` under `%LocalAppData%\MAFBot`, and `RestartPolicy.ShouldRestart` decides from that plus the
timestamps in `restart-attempts.txt`. Settings (`Resilience:AutoRestart:*`):

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | true | Whether a run that did not end by choice may be started again. |
| `MaxRestarts` | 3 | Restarts counted inside the window; `0` disables restarting and keeps the logging. |
| `WindowMinutes` | 10 | Sliding window for those restarts. Attempts stamped in the future are not counted. |

An exit the user asked for (`deliberate`) always wins over recent crashes, and a normal shutdown (`clean`) is never
restarted: only a run that never wrote its ending (`running` left in the file) counts as unexpected. A run started this
way says so once, in a tray notification, and writes the same to `logs/desktop.log`. That file is bounded: when it passes
1 MiB it is moved aside to `desktop.log.1` before the next line is appended, so the most that ever accumulates is 2 MiB and
one generation of history stays readable. Losing the file to size would cost more than a line over the limit, so a roll that
cannot run (the archive name held open by another process, say) is skipped and the line is written anyway.

A silent self-update is the one stop the supervisor must never undo: the app writes the `clean` marker *before* handing the
relaunch to the installer, so the setup is the only thing that brings Asterly back. If the installer's own launch fails
(antivirus block, UAC or SmartScreen cancelled, setup file gone), nothing stops the app, so it keeps running: it writes
the `running` marker back, logs why, and tells the user the update was not installed, so a later crash is still
restarted. If the setup does start and then the app is stopped, only the installer brings it back, because restarting
automatically would resurrect the previous version over the files the installer is writing.

An installer started by hand or by a deployment tool is the other half of that rule (#1041): Setup publishes the mutexes
`Asterly.Setup` and `Global\Asterly.Setup` while it holds the program folder (`installer/Asterly.iss`), and a watcher that
finds either name answers "skipped" instead of restarting — it logs `Auto-restart skipped while Setup is running` and
records no attempt, so a long install cannot burn the cap. The name is the whole evidence: it dies with Setup, so an
install that is killed or crashes cannot leave Asterly unwatched, and the next tick restarts as usual. A silent install
that still exits with code 5 (the executable locked) is retried once Setup's own restart of the app has finished.

The supervisor itself is the same executable run as `Asterly.exe --watch`, from a per-user scheduled
task (`AsterlyWatchdog`, every minute, registered from an XML definition so it also runs on battery) that the uninstaller removes. Three rules bound it: the task is
created only for someone who turned on **Start with Windows**, and repaired at startup only when that
registry entry already exists, so Asterly never adds sign-in persistence nobody asked for; switching
`Enabled` off or setting `MaxRestarts` to `0` removes that task on the next launch, and a watcher started
afterwards exits before its first evaluation instead of spending six hours deciding to do nothing, because
persistence implementing a behaviour the user turned off is the thing #209 promised it would not be
(settings this app cannot read count as "restart", so an unreadable file never deletes the task); the startup repair
re-applies the task on every start (`schtasks /create /f` is idempotent) instead of first asking whether it already
exists, and records the outcome either way: the answer of that query used to be read from English text, which Windows
localises, so on a non-English machine an absent task reported "exists", nothing was created and `desktop.log` said
nothing at all (#235); and
liveness is decided from the PID recorded in `session-state.txt`, never from `/api/health/ready`, because a
paused LLM endpoint is not a dead app. A watcher never takes the app's
single-instance mutex, and its own mutex stops a per-minute task from stacking up. When the cap is hit the supervisor
gives up and logs `Restart cap reached` once, leaving Asterly stopped until it is started by hand. Counting that cap needs
`restart-attempts.txt` to be writable: if writing it fails the supervisor does not start a new instance at all, because an
attempt it cannot record is an attempt it cannot count, and logs why. Keep the data folder writable, or auto-restart
degrades to manual starts.

## Room interruptions

Only one run may be active per room. A message sent while a run is active is stored and answered with HTTP 202
(`queued: true`); the run adds it to its context at the next turn boundary (see
[decision 0009](decisions/0009-messages-queue-during-a-run.md)). Sending with `replaceActiveRun: true` cancels the
active run instead. Stop is the only way to end a run early. If a chat stream drops, the UI reports the lost connection, polls for the backend and reloads
persisted messages and approvals; if the run is still active, it follows its state until it ends. An interrupted
stream is not replayed, and unpersisted partial output may be lost.
