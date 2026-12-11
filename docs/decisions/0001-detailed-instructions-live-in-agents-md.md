# 0001 Detailed instructions live in AGENTS.md
Status: accepted
Date: 2026-12-08
Context: room rules are capped at 4000 characters (`RoomsEndpoints.MaxRoomRulesLength`); the bots needed more detail.
Decision: the room rules keep a short summary and point to `AGENTS.md`, which bots read with `room_read_file` before
each issue and after memory compaction. Pull request #253.
Update (#453, issue 453): the files inside a room's allowed folders are also injected into every turn by
`AgentsMdContext`, which now scans only the repository owning each root folder - a nested checkout (a directory with
a `.git` file or folder: a linked worktree or a clone) is skipped, because its AGENTS.md is the file as of an older
commit and the stale copy would crowd out the current one. An injected file is still capped: when it exceeds
`MaxFileCharacters` the cut lands on a line boundary and the headings of the sections that did not fit are listed
with a `room_read_file <path>` pointer, so a bot knows what it has not seen.
Consequences: bots spend one file read per issue only for the parts that did not fit the cap; everything else arrives
in the prompt. Support for AGENTS.md at global and room level is issue #249.
