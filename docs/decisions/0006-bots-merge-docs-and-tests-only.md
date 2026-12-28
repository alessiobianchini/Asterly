# 0006 Bots may merge docs-only and test-only PRs
Status: superseded by 0021
Date: 2026-12-09
Context: the supervisor merging every PR is the bottleneck. `main` is protected since 2026-12-09 (four required checks, admins not enforced); the
native GitHub tools cannot merge by design (`GitHubPluginProvider.cs:114`), so the path and reviewer rules below are enforced by instructions only.
Decision: a bot that is not the author may merge a PR whose files are all docs or tests, under the gate in "Merging by
bots" (`AGENTS.md`). Everything else, and every release, stays with the supervisor (0004, 0005).
Consequences: low blast radius: red PRs cannot merge, and only docs and tests are delegated. Review after two weeks
without a wrong merge before widening.

## What is and is not enforced (455)

- Enforced by code: `gh pr merge ... --admin` (any position of the flag, also behind global flags or with quotes) and
  the REST merge endpoints (`gh api .../pulls/<n>/merge`, `.../merges`, any method) are refused by both channels that
  reach `gh` with free arguments — `terminal_exec` / `terminal_exec_critical` / Turbo
  (`TerminalCommandClassifier.HasPrivilegeBypass`) and `cli_run_agent` (`CliAgentPluginProvider.IsMergeBypass`).
  `gh pr merge <n> --squash --delete-branch --match-head-commit <sha>` stays allowed.
- Not enforced by code: the docs/tests-only file limit, and `enforce_admins` on `main` (repository settings are
  human-only). A non-admin bypass is now impossible from a bot; an admin who types `--admin` by hand is still
  stopped only by branch protection settings.
- Out of reach: `claude` / `agy` / `codex` launched through `cli_run_agent` run their own tool loop, so a merge
  issued by such a nested agent is not seen by our classifiers. The limit there is that CLI's permission system, not
  this code.

