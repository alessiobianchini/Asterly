$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Assert-ReleaseChecksGreen.ps1')

# Fixture-fed: no live API call, so what is under test is the gate's parsing and its fail-closed rule.
$required = @(
    '.NET 11 Build & Test',
    'Desktop Build',
    'React Lint, Test & Build',
    'UI Accessibility & Visual Regression'
)

function New-CheckRun {
    param([string]$Name, [string]$Status, [string]$Conclusion)
    [pscustomobject]@{ name = $Name; status = $Status; conclusion = $Conclusion }
}

function Get-GreenRuns {
    param([string]$Name, [string]$Status, [string]$Conclusion)
    # Every required check green except $Name, which gets the supplied status/conclusion.
    return @($required | ForEach-Object {
        if ($_ -eq $Name) { New-CheckRun $_ $Status $Conclusion } else { New-CheckRun $_ 'completed' 'success' }
    })
}

function Assert-GatePasses {
    param([string]$Name, [object[]]$CheckRuns)
    $failures = @(Get-GreenCheckFailures -CheckRuns $CheckRuns -Checks $required)
    if ($failures.Count -gt 0) { throw "$Name must pass the gate: $($failures -join '; ')" }
}

function Assert-GateBlocks {
    param([string]$Name, [object[]]$CheckRuns, [string]$ExpectedMessagePart)
    $failures = @(Get-GreenCheckFailures -CheckRuns $CheckRuns -Checks $required)
    if ($failures.Count -eq 0) { throw "$Name must block the release, but the gate passed it." }
    $joined = $failures -join '; '
    if ($joined -notlike "*$ExpectedMessagePart*") { throw "$Name must name '$ExpectedMessagePart', got: $joined" }
}

# AC2: all four required checks completed 'success' on the tagged SHA -> the release proceeds.
Assert-GatePasses 'All checks green' (@($required | ForEach-Object { New-CheckRun $_ 'completed' 'success' }))

# A failing suite blocks and is named in the message.
Assert-GateBlocks 'Failed backend' (Get-GreenRuns '.NET 11 Build & Test' 'completed' 'failure') '.NET 11 Build & Test'

# AC1: a required check that never ran (for example a run that only shows GitGuardian) blocks.
Assert-GateBlocks 'Missing required check' (@($required | Select-Object -Skip 1 | ForEach-Object { New-CheckRun $_ 'completed' 'success' })) 'did not run'

# A check that is still running or queued is not a pass.
Assert-GateBlocks 'Pending frontend' (Get-GreenRuns 'React Lint, Test & Build' 'in_progress' $null) 'in_progress/'
Assert-GateBlocks 'Queued desktop' (Get-GreenRuns 'Desktop Build' 'queued' $null) 'queued/'

# Any non-success conclusion blocks, including a silently skipped or cancelled job.
foreach ($conclusion in @('cancelled', 'timed_out', 'skipped', 'neutral', 'action_required', 'failure')) {
    Assert-GateBlocks "Non-success $conclusion" (Get-GreenRuns 'UI Accessibility & Visual Regression' 'completed' $conclusion) 'is not green'
}

# Fail closed on duplicates: if any run of a name is not green, the release is blocked.
Assert-GateBlocks 'Duplicate with one failed run' (
    (@($required | ForEach-Object { New-CheckRun $_ 'completed' 'success' })) + @(New-CheckRun 'Desktop Build' 'completed' 'failure')
) 'Desktop Build'

# Parsing: the API payload shape the gate consumes (one object per line, as `gh api --jq` emits).
$payload = @(
    '{"name":".NET 11 Build & Test","status":"completed","conclusion":"success"}',
    '{"name":"Desktop Build","status":"completed","conclusion":"success"}',
    '{"name":"React Lint, Test & Build","status":"completed","conclusion":"success"}',
    '{"name":"UI Accessibility & Visual Regression","status":"completed","conclusion":"success"}'
) | ForEach-Object { $_ | ConvertFrom-Json }
Assert-GatePasses 'Green check-run payload' @($payload)

# The gate is driven by the CI job names, so a rename must be caught here rather than in a release run.
$workflow = Get-Content -Raw (Join-Path (Join-Path $PSScriptRoot '..') 'workflows\ci.yml')
foreach ($name in $required) {
    $escaped = [regex]::Escape($name)
    if ($workflow -notmatch "(?m)^\s+name:\s*$escaped\s*$") { throw "Required check '$name' is no longer a job name in ci.yml." }
}

Write-Output 'Release CI gate tests passed: green proceeds; failed, missing, pending, queued, non-success and duplicate-not-green block.'
