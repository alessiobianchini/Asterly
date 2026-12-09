# 0005 Merge gate is mechanical
Status: accepted
Date: 2026-12-09
Context: bot claims about CI were often wrong; `state: success` alone cannot tell all jobs green from only GitGuardian.
Decision: the supervisor merges only when the head SHA has at least 4 completed checks including `.NET 11 Build &
Test`, all `success`, and the PR is mergeable. No model scores PRs; model reviewers give findings, not verdicts on merge.
Consequences: see issue #245. A model-based triage of the backlog may be tried later on a sample, not for merges.
