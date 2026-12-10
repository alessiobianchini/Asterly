# 0010 A bot can hand a lookup to a read-only helper
Status: accepted
Date: 2026-12-10
Context: bots read large files and long search results themselves, which fills their context window and degrades later
answers; turns in a room are strictly sequential. Running several bots at once was considered and left for later: it
needs thread-safe history, counters and a per-turn DbContext, and the shared LLM endpoint may not take the load.
Decision: bots that have room filesystem or memory tools also get `research_subtask(question)`. It runs a helper agent
with its own context on the same endpoint and returns a short answer (at most 4000 characters). The helper gets only
the read-only room tools (`room_list_directory`, `room_read_file`, `room_search_files`, `room_search_code`,
`memory_search`); it has no write, terminal, network or plugin tool, and no helper of its own. At most two helpers run
at once across the process and each is cut off after two minutes with a "timed out" answer. The tool is Tier 0 and the
call counts as a tool read for the run's taint guard (issue 109), so the helper adds no way for private data to leave.
Consequences: the helper's own tokens are not yet counted in the caller's run budget (follow-up if it matters). Its
tool calls are not shown in the transcript, only the question and the answer.
