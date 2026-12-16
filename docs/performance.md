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
Until #675 each "load older" click prepended another 200 with no ceiling, so growth was linear: about 2,900 nodes per
click, and a fully scrolled 5,000-message room projected to about 72,500 nodes. Those two rows above are the
pre-#675 measurement, kept as the "before" of the change.

## Frontend: mount ceiling (#675)

`src/asterly-web/src/transcriptWindow.ts` bounds what the transcript mounts to
`TRANSCRIPT_MOUNTED_PAGE_LIMIT` (2) pages, i.e. 400 bubbles, and moves that window instead of growing it: each
"load older" click reveals the page the fetch prepended and releases an equal page at the other end. The slide
happens only once that page has arrived (#687), so a failed history request leaves the reading position where it
was instead of moving it a page into messages that never loaded. The DOM size
therefore stops rising once the ceiling is reached, however far the user pages back. A search is a jump to specific
text, so it reads the whole loaded history rather than the window.

The 5,000-message room that used to project to ~72,500 nodes now stays at the 400-bubble window; the test prints the
node count and the per-bubble cost at that ceiling. `e2e/perf.spec.ts` asserts the ceiling rather than the old slope:
mounted bubbles equal `200 * 2` after paging, mounted nodes stay inside the same per-bubble budget as the first page,
and paging past the newest page leaves a "Jump to newest messages" control. Tightening these bounds needs a new
measurement here, written with the command, machine and date.
Time to first paint (about 0.8 to 1.1 s locally) is printed but deliberately not asserted.
