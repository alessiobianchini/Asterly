# 0001 Detailed instructions live in AGENTS.md
Status: accepted
Date: 2026-12-08
Context: room rules are capped at 4000 characters (`RoomsEndpoints.MaxRoomRulesLength`); the bots needed more detail.
Decision: the room rules keep a short summary and point to `AGENTS.md`, which bots read with `room_read_file` before
each issue and after memory compaction. Pull request #253.
Consequences: bots spend one file read per issue. Support for AGENTS.md at global and room level is issue #249.
