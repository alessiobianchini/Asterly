# Resilience: retries and timeouts

## LLM calls

Settings (`Resilience:*` in `appsettings.json`):

| Key | Default | Meaning |
|---|---|---|
| `ConnectTimeoutSeconds` | 10 | Opening the TCP/TLS connection to the LLM endpoint. |
| `ResponseTimeoutSeconds` | 120 | Waiting for the first streamed update (or for a whole non-streaming answer). |
| `StreamIdleTimeoutSeconds` | 90 | After the first update, waiting for the next one. Paused while a tool runs. |
| `MaxAttempts` | 3 | Attempts per call, including the first. |
| `BaseDelayMilliseconds` | 1000 | Base of the exponential backoff (with jitter). |
| `MaxRetryDelaySeconds` | 30 | Longest wait; a longer `Retry-After` fails the call instead of waiting. |

Retried: HTTP 429, 408, 5xx, network errors, timeouts. Not retried: other 4xx (e.g. 401, 404) and unexpected errors.
`Retry-After` is honored. Stop cancels a pending retry immediately.

- **Bot turns** (`GroupChatOrchestrator.StreamWithRetryAsync`): retried only before the first token or tool call of
  the turn's first round. After that a retry could repeat visible text or a tool with side effects, so the turn fails
  with a clear message. An idle stream after the first token is never retried.
- **Speaker selection and memory compaction** (`LlmResilience.GetResponseWithRetryAsync`): no tools, no side effects,
  so every transient failure is retried. Compaction stays within its own 60-second budget and, if it still fails, the
  run continues without it.
- The OpenAI SDK's own retry policy is off (`ClientRetryPolicy(0)`): all retries are counted and bounded here.
- Metrics: `mafbot.llm.attempts`, `mafbot.llm.retries{reason}`, `mafbot.llm.timeouts`. Logs carry endpoint name,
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
- Asterly never retries an MCP tool call. Per the SDK documentation (ModelContextProtocol 2.4.0), when an SSE stream
  drops the client reconnects up to 5 times with `Last-Event-ID` to resume that stream; it is documented as resuming,
  not re-sending the request. This was not verified against a live server.
- MCP tools are approval-gated according to the bot policy and tool classification; Turbo Mode supervises every tool call.
- The Asterly cancellation budgets apply to both HTTP and stdio transports. Automated transport tests exercise HTTP;
  stdio process shutdown on timeout and SSE resume against a live MCP server have not been independently verified.

## Room interruptions

Only one run may be active per room. A second tab receives HTTP 409 and can explicitly replace the run, which
cancels the first. If a chat stream drops, the UI reports the lost connection, polls for the backend and reloads
persisted messages and approvals; if the run is still active, it follows its state until it ends. An interrupted
stream is not replayed, and unpersisted partial output may be lost.
