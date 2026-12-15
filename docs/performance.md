# Performance baseline (#607)

Reference numbers for a fleet-scale install: many rooms, one very long room. They exist so a regression
(N+1 queries, a lost index, an unbounded render) has something to be compared against. The bounds in the tests are
deliberately generous: they trip on an order-of-magnitude regression, not on a slower laptop.

## Backend: 200 rooms, 10,000 messages

Measured by `tests/Asterly.Api.Tests/LongChatPerformanceBaselineTests.cs`, which seeds a temporary SQLite database
and times the calls the web app makes on startup and when it pages history.

Command:

```powershell
dotnet test tests/Asterly.Api.Tests/Asterly.Api.Tests.csproj --filter FullyQualifiedName~LongChatPerformanceBaselineTests --logger "console;verbosity=detailed"
```

Machine: Microsoft Windows 10.0.22621, 8 logical CPUs, .NET 11.0.0. Debug build, one run, 2026-08-XX.

| Step | Measured | Bound asserted |
| --- | --- | --- |
| Seed 200 rooms / 10,000 messages | 5,528 ms (total seeding 5.53 s) | 120 s |
| `GET /api/rooms` (202 rooms) | 19 ms | 10 s |
| `GET /api/rooms/{id}/messages` (whole history, 5,000 rows) | 63 ms | 10 s |
| `GET /api/rooms/{id}/messages?limit=200` | 14 ms | 2 s |
| `GET /api/rooms/{id}/messages?limit=200&before=...` | 8 ms | 2 s |
| Process working set after the run | 180 MiB | not asserted |

The room count is read from the database (202) rather than hardcoded: the test seeds 200 fleet rooms plus the long
room, and the host seeds its own rooms, so the assertion is "every room in one bounded round trip", whatever else is
on the machine.

The unpaged whole-history read is the case #305 paging protects against; 63 ms for 5,000 rows is why no limit is not
an emergency on the API side.

## Frontend: long transcript render

**No numbers yet.** `src/asterly-web/e2e/perf.spec.ts` measures the browser cost of a 5,000-message room (bubbles
mounted, DOM nodes, milliseconds to first paint) with the API mocked, and its assertions are the regression tripwire:
the first screen stays capped at one 200-message page (`useRoomChat.ts` `MESSAGE_PAGE_SIZE`), and each
"load older" click prepends another 200 with no ceiling, so node growth is linear in pages loaded.

Two things stand between these numbers and this document:

1. The spec is not wired into CI. `ci.yml` runs `test:e2e` (`playwright.config.ts`, `testMatch: flows.spec.ts`) and
   `test:browser` (`playwright.audit.config.ts`, `testMatch: ui.spec.ts`); neither matches `perf.spec.ts`, and
   `pnpm test:perf` is invoked by no workflow step. Until that changes the spec's green status proves nothing.
2. It has never executed anywhere. Locally the run dies in the config's `webServer` with
   `ERR_PNPM_CMD_SHIM_READ_MANIFEST ... untrusted mount point (os error 448)`, the broken pnpm module tree the room
   has hit in several worktrees, so no frontend figure below is estimated or invented: there simply are none.

When the wiring lands, fill this section in from the `[perf]` lines the run prints, with the same hardware line.
