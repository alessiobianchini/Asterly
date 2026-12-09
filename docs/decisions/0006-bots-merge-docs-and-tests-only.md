# 0006 Bots may merge docs-only and test-only PRs
Status: accepted
Date: 2026-12-09
Context: the supervisor merging every PR is the bottleneck; but `main` is not protected (no required checks) and the
native GitHub tools cannot merge by design (`GitHubPluginProvider.cs:114`), so the gate is enforced by instructions only.
Decision: a bot that is not the author may merge a PR whose files are all docs or tests, under the gate in "Merging by
bots" (`AGENTS.md`). Everything else, and every release, stays with the supervisor (0004, 0005).
Consequences: low blast radius while the gate is unenforced. Before widening this, protect `main` with the four required
checks (repository setting, human decision). Review after two weeks without a wrong merge.
