$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..'))
$restorePath = [IO.Path]::Combine($root, '.github', 'workflows', 'dependabot-nuget-lock-restore.yml')
$commitPath = [IO.Path]::Combine($root, '.github', 'workflows', 'dependabot-nuget-lock-commit.yml')
$ciPath = [IO.Path]::Combine($root, '.github', 'workflows', 'ci.yml')
$selectorPath = [IO.Path]::Combine($root, '.github', 'actions', 'select-ci-suites', 'action.yml')

foreach ($path in @($restorePath, $commitPath, $ciPath, $selectorPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Required workflow file '$path' is missing."
    }
}

$restoreWorkflow = Get-Content -LiteralPath $restorePath -Raw
$commitWorkflow = Get-Content -LiteralPath $commitPath -Raw
$ciWorkflow = Get-Content -LiteralPath $ciPath -Raw
$selectorAction = Get-Content -LiteralPath $selectorPath -Raw

$restoreRequirements = [ordered]@{
    'pull_request trigger' = '(?m)^  pull_request:\s*$'
    'Dependabot-only same-repository NuGet branch gate' = "github.actor == 'dependabot\[bot\]' && github.event.pull_request.head.repo.full_name == github.repository && startsWith\(github.event.pull_request.head.ref, 'dependabot/nuget/'\)"
    'read-only token permission' = '(?m)^permissions:\s*\r?\n  contents: read\s*$'
    'full solution lock refresh' = 'dotnet restore Asterly\.sln --force-evaluate --source https://api\.nuget\.org/v3/index\.json'
    'lockfile artifact upload' = 'actions/upload-artifact@'
    'no privileged pull_request_target trigger' = '(?s)\A(?:(?!pull_request_target).)*\z'
}
foreach ($requirement in $restoreRequirements.GetEnumerator()) {
    if ($restoreWorkflow -notmatch $requirement.Value) {
        throw "Restore workflow is missing or violates '$($requirement.Key)'."
    }
}
if ($restoreWorkflow -match '(?m)^  [a-z-]+:\s*write\s*$') {
    throw 'The restore workflow must not have any write-capable permission.'
}

$commitRequirements = [ordered]@{
    'workflow_run trigger' = '(?m)^  workflow_run:\s*$'
    'expected source workflow' = 'Dependabot NuGet Lockfile Restore'
    'serialized writer without cancellation' = '(?s)concurrency:.*?cancel-in-progress: false'
    'Dependabot-only run gate' = "github.event.workflow_run.actor.login == 'dependabot\[bot\]'"
    'same-repository run gate' = 'github.event.workflow_run.head_repository.full_name == github.repository'
    'Dependabot NuGet branch gate' = "startsWith\(github.event.workflow_run.pull_requests\[0\].head.ref, 'dependabot/nuget/'\)"
    'actions permission for artifact and CI dispatch' = '(?m)^\s+actions: write\s*$'
    'contents permission for the PR branch update' = '(?m)^\s+contents: write\s*$'
    'read-only pull request metadata access' = '(?m)^\s+pull-requests: read\s*$'
    'PR validation before checkout' = 'id: validate-pr'
    'checkout gated on open PR validation' = "steps\.validate-pr\.outputs\.open == 'true'"
    'artifact download' = 'actions/download-artifact@'
    'head SHA race check' = 'pullRequest\.head\.sha\s*-ne\s*\$metadata\.headSha'
    'explicit main branch push guard' = "pullRequest\.head\.ref -eq 'main'"
    'tracked lockfile allowlist' = "git ls-files -- ':\(glob\)\*\*/packages\.lock\.json'"
    'lockfile-only staging' = "git add -u -- ':\(glob\)\*\*/packages\.lock\.json'"
    'push only to the PR branch' = 'git push origin "HEAD:\$env:PR_BRANCH"'
    'CI dispatch after the PR update' = 'actions/workflows/ci\.yml/dispatches'
}
foreach ($requirement in $commitRequirements.GetEnumerator()) {
    if ($commitWorkflow -notmatch $requirement.Value) {
        throw "Commit workflow is missing or violates '$($requirement.Key)'."
    }
}
$unexpectedWriterPermissions = [regex]::Matches($commitWorkflow, '(?m)^      (?!actions: write$|contents: write$|pull-requests: read$)[a-z-]+:\s*\S.*$')
if ($unexpectedWriterPermissions.Count -gt 0) {
    throw "The writer workflow has unexpected permissions: $($unexpectedWriterPermissions.Value -join ', ')."
}
if ($commitWorkflow -match '(?i)\bdotnet\b|\b(?:pwsh|powershell)\s+-File\b|\bInvoke-Expression\b|\biex\b') {
    throw 'The write-capable workflow must not execute commands or scripts from PR code.'
}
if ($commitWorkflow -match 'pull_request_target') {
    throw 'The lockfile writer must not use pull_request_target.'
}

if ($ciWorkflow -notmatch '(?m)^  workflow_dispatch:\s*$') {
    throw 'The CI workflow must support workflow_dispatch so the updated Dependabot PR is revalidated.'
}
if ($selectorAction -notmatch '(?m)^\s*& \./\.github/scripts/Test-DependabotNuGetLockfiles\.ps1\s*$') {
    throw 'The CI suite selector must run Test-DependabotNuGetLockfiles.ps1.'
}

Write-Output 'Dependabot NuGet lockfile workflow tests passed: restore is read-only and the writer validates and pushes only lockfiles.'
