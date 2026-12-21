# 0018 Dependabot NuGet lockfile workflow boundary
Status: accepted
Date: 2026-12-21
Context: Issue 855 needs refreshed solution lockfiles pushed to Dependabot PRs without granting write access to PR code.
Decision: Restore in a read-only `pull_request` workflow, pass only tracked lockfile data through an artifact, and validate the run, PR author, repository, branch and head SHA in a privileged `workflow_run` before committing.
Consequences: The writer requires `contents: write`, `actions: write` to dispatch CI after a `GITHUB_TOKEN` push, and `pull-requests: read`; it never runs the PR's build or restore logic. Revisit if the workflow cannot prove that the artifact belongs to the current Dependabot PR head.
