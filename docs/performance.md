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

Machine: Microsoft Windows 10.0.22621, 8 logical CPUs, .NET 11. Debug build, one run, 2026-12-15.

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

`e2e/perf.spec.ts` mounts a mocked 5,000-message room (API mocked, no backend) and counts the bubbles and DOM nodes.
It runs in the existing UI Accessibility job: `playwright.audit.config.ts` matches `ui.spec.ts` and `perf.spec.ts`.
The bound is a node count only, never wall-clock time, so it does not flake on a slow runner. `pnpm test:perf` runs it
alone. First measured on Windows, Chromium, 2026-12-15:

| Step | Bubbles mounted | DOM nodes |
|---|---|---|
| Open the room | 200 | 3,060 |
| After 1 "load older" click | 400 | 5,960 |
| After 5 clicks | 1,200 | 17,564 |

Opening the room is capped at one 200-message page (`useRoomChat.ts` `MESSAGE_PAGE_SIZE`), about 15 nodes per bubble.
Each "load older" click prepends another 200 with no ceiling, so growth is linear: about 2,900 nodes per click, and a
fully scrolled 5,000-message room projects to about 72,500 nodes. The test fails if the first screen stops being one
page or if a bubble costs more than four times what was measured; tightening the bound needs a new measurement here.
Time to first paint (about 0.8 to 1.1 s locally) is printed but deliberately not asserted.
