# 0007 Approval tiers for cli_run_agent and github_comment; Tier3Supervisor stays
Status: accepted
Date: 2026-12-09
Context: an external audit found the tier table disagrees with `ApprovalClassificationRegistry.cs:236-245` (#284) and
that `TurboMode:Tier3Supervisor` is undocumented while three documents say no LLM decides risk (#285). The room runs in
Turbo, which is full permissions (#60, #278), so tiers do not apply there; no bot uses `cli_run_agent` today.
Decision: `cli_run_agent` and `github_comment` become Tier 3 (human approval outside Turbo). `room_write_file` and
`room_edit_file` stay Tier 1 (folder allow-list limits them). The Tier3Supervisor stays, off by default, documented with
a security warning, and does not receive the room rules in its prompt. A test checks the document table against the registry.
Consequences: outside Turbo, each CLI agent run or GitHub comment needs approval. Code and test changes are tracked in
#284 and #285. Revisit if bots start using `cli_run_agent`.
Update 2026-12-09 (#285): the Tier3Supervisor prompt no longer includes the room rules, the setting is documented in
`docs/configuration.md` with a security warning, and `architecture-security.md` names it as the one non-deterministic path.
