# 0012 The product is Asterly; some MAFBot names stay on purpose
Status: accepted
Date: 2026-12-11
Context: #433. About 1,100 lines still say MAFBot, and about ten names are stored on users' machines or read by copies already installed.
Decision: these stay MAFBot for good: the Data Protection application name `MAFBot` and purpose `MAFBot.Secrets.v1`, the installer `AppId`, the data folder `%LOCALAPPDATA%\MAFBot` and `mafbot.db` (owner choice, 2026-12-10).
Decision: user-visible text, docs prose and user agents say Asterly at once. The metrics meter and instruments become `Asterly` / `asterly.*` with no dual emission (no external dashboards exist).
Decision: cookie `asterly_access` (the old cookie is accepted for one release); mutexes, run key and `Software\MAFBot` are migrated by the new build; `ASTERLY_*` variables win over `MAFBOT_*`, with one deprecation log.
Decision: `Asterly.exe` and `Asterly-Setup.exe` replace the old names. Both setup names are published, same bytes and both in `SHA256SUMS`, for 2 releases; the updater looks for the new name first.
Decision: projects, solution and namespaces are renamed in one mechanical pull request, merged when no other pull request is open and no bot worktree is active.
Consequences: `git grep -i mafbot` should return only the permanent names, this note and `docs/superpowers`. The old setup name, cookie and variable fallbacks are dropped after the 2 releases, once an in-place update of an existing install has been shown to work.
Update 2026-12-31: the owner confirmed that no install older than 1.17.28 remains. The old cookie, mutexes, run key, `Software\MAFBot`, `MAFBOT_GITHUB_TOKEN`, the updater's old asset name and the installer's cleanup of `MAFBot.exe` are removed. The updater still deletes old `MAFBot-Setup-*.exe` downloads. Releases no longer publish `MAFBot-Setup.exe`, and the signing variables have only their `ASTERLY_` names (owner approval, 2026-12-31).
