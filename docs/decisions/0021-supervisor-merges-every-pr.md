# 0021 The supervisor merges every PR
Status: accepted
Date: 2026-12-28
Context: 0006 let a non-author bot merge docs-only and test-only PRs, but room rule 5 says bots never merge and room
rules outrank `AGENTS.md` (`docs/room-rules.md:4`). The lane was therefore dead text that kept getting invoked: it
caused a bot merge of #983 and a round-trip where two bots declined #985. Supervisor decision on #986: rule 5 wins.
Decision: bots do not merge any PR, docs-only and test-only included, unless the supervisor names that PR number and
head SHA with an explicit go in the room or on the PR. `AGENTS.md` "Merging by bots" keeps the four-evidence checklist
as the gate the supervisor uses, not as bot authority.
Consequences: the supervisor is the bottleneck for merges again - that is the accepted cost of one owner for every
irreversible step (0004, 0005). Nothing in code changes: the classifier refusals listed in 0006 stay as they are, and
`--match-head-commit` remains the only merge form a bot may run, now reachable only after a named go.
