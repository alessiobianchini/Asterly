# Configuration

MAFBot reads standard ASP.NET Core configuration sources. Values in `appsettings.json` can be overridden with
environment variables using double underscores, for example `Limits__MaxTokensPerRun=300000`.

## Application settings

| Key | Default | Description |
| --- | --- | --- |
| `ConnectionStrings:DefaultConnection` | `Data Source=mafbot.db` | SQLite connection string. |
| `DataProtection:KeysPath` | `<database file>.keys` beside the database | Optional Data Protection key-ring directory. |
| `Approvals:TimeoutMinutes` | `120` | Minutes before an unanswered approval expires; must be positive. |
| `Approvals:ApprovalOverrides` | `{}` | Per-tool tier overrides; see [approval classification](../APPROVAL_CLASSIFICATION.md). Invalid tiers fail application startup. |
| `Limits:MaxTurnsPerRun` | `50` | Global maximum bot turns per run. A room may set a lower cap. |
| `Limits:MaxTokensPerRun` | `200000` | Global per-run token budget across model calls. A room may set a lower budget. Provider usage is used when available; otherwise MAFBot estimates at four characters per token. |
| `TurboMode:Supervisor:MaxToolCallsPerRun` | `50` | Turbo tool calls allowed before further calls require approval. |
| `TurboMode:Supervisor:MaxRepeatedCalls` | `3` | Repeated identical calls allowed before the next call is escalated. |
| `TurboMode:Supervisor:RepeatedCallWindowSeconds` | `60` | Time window used to count repeated calls. |
| `TurboMode:Supervisor:BlockedCommands` | `rm -rf`, `git reset --hard`, `git push --force`, `sudo`, `drop table`, `delete from`, `truncate table` | Additional command patterns to block from automatic approval. Configured values are added to the defaults. |
| `TurboMode:Supervisor:BlockedPaths` | `.env`, `*.secret`, `*.pem`, `id_rsa` | Additional protected path patterns. Configured values are added to the defaults. |
| `TurboMode:Supervisor:AllowedExternalHosts` | `localhost`, `127.0.0.1`, `::1`, `api.github.com` | Legacy setting retained for compatibility; external mutations require approval regardless of this list. |
| `Resilience:ConnectTimeoutSeconds` | `10` | LLM connection timeout. |
| `Resilience:ResponseTimeoutSeconds` | `120` | Maximum wait for the first LLM response update. |
| `Resilience:MaxAttempts` | `3` | Maximum attempts for retryable LLM failures; capped at 10. |
| `Resilience:BaseDelayMilliseconds` | `1000` | Base delay for exponential retry backoff. |
| `Resilience:MaxRetryDelaySeconds` | `30` | Maximum retry delay, including a provider's `Retry-After`. |
| `Resilience:StreamIdleTimeoutSeconds` | `90` | Maximum idle wait between streamed response updates. |
| `Support:LogsDirectory` | `<database folder>/logs` | Folder whose `*.log` files the support bundle includes. |
| `Access:AllowRemote` | `false` | Allow non-loopback API access. See the [security model](architecture-security.md#security-model) before enabling. |
| `RateLimiting:ChatPermitsPerMinute` | `60` | Chat requests per client IP per minute. |
| `RateLimiting:ApiPermitsPerMinute` | `300` | Protected API requests per client IP per minute. |
| `Cors:AllowedOrigins` | `http://localhost:5173` | Browser origins allowed by the API. |
| `ForwardedHeaders:KnownProxies` | unset | Proxy IP addresses permitted to supply forwarded headers. |
| `ForwardedHeaders:KnownNetworks` | unset | Proxy networks permitted to supply forwarded headers. |
| `Logging:LogLevel:Default` | `Information` | Default .NET logging level. |
| `Logging:LogLevel:Microsoft.AspNetCore` | `Warning` | ASP.NET Core logging level. |
| `Logging:Console:FormatterName` | `json` | Console log formatter. |
| `Logging:Console:FormatterOptions:IncludeScopes` | `true` | Include logging scopes in console output. |
| `Logging:Console:FormatterOptions:TimestampFormat` | `yyyy-MM-ddTHH:mm:ss.fffZ` | Console timestamp format. |
| `Logging:Console:FormatterOptions:UseUtcTimestamp` | `true` | Emit console timestamps in UTC. |
| `AllowedHosts` | `*` | ASP.NET Core host filtering. With remote access disabled, MAFBot separately enforces a loopback `Host`. |

All three numeric Turbo supervisor settings must be integers from 1 through 100,000. They are read when a
Turbo-enabled room starts a run, and invalid values fail that run explicitly when the settings are read.
For Limits, missing, invalid, or non-positive values use the defaults above. Room turn and token caps can lower, but
not raise, the global limits.

The API can also be bound through the standard `urls` or `Kestrel:Endpoints` settings. With remote access disabled,
configure loopback addresses only. Provider credentials and plugin settings are managed in the application and
stored in SQLite; secret-valued fields are encrypted at rest.

Bot-level `skillProfile`, `defaultSkillsEnabled`, and `skillOverridesJson` settings are managed under
**Settings > Bots > Default skills**, persisted in SQLite, and included in settings export/import. They affect
prompt guidance only, not tool permissions. See [default skills](default-skills.md) for profiles, customization,
source adoption evidence, and licensing.
