$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Assert-ReleaseChecksGreen.ps1')

# Fixture-fed: no live API call, so what is under test is the gate's parsing and its fail-closed rule.
# The list lives in the gate itself; duplicating it here would let the script and the test drift apart
# while both stayed green, which is the silent-coverage hole this file exists to close.
$required = $RequiredChecks
if (-not $required -or $required.Count -eq 0) { throw 'RequiredChecks is empty in Assert-ReleaseChecksGreen.ps1, so the gate would require nothing.' }

function New-CheckRun {
    param(
        [string]$Name,
        [string]$Status,
        [string]$Conclusion,
        [int]$Attempt = 1,
        [long]$Id = 0,
        [string]$StartedAt = ''
    )
    [pscustomobject]@{
        name         = $Name
        status       = $Status
        conclusion   = $Conclusion
        run_attempt  = $Attempt
        id           = $Id
        started_at   = $StartedAt
    }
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

# Several runs of one job name on the same commit (a re-run, or a second workflow run such as the
# weekly schedule): the newest one decides, so an older red run cannot wedge a tag forever. Ids and
# start times carry the discriminator, because the commits endpoint sends no usable run_attempt.
$others = @($required | Where-Object { $_ -ne 'Desktop Build' } | ForEach-Object { New-CheckRun $_ 'completed' 'success' })

Assert-GateBlocks 'Both runs not green' (
    $others + @((New-CheckRun 'Desktop Build' 'completed' 'failure' -Id 200), (New-CheckRun 'Desktop Build' 'completed' 'cancelled' -Id 100))
) 'Desktop Build'

Assert-GatePasses 'Older run failed, newer green' (
    $others + @((New-CheckRun 'Desktop Build' 'completed' 'failure' -Id 100), (New-CheckRun 'Desktop Build' 'completed' 'success' -Id 200))
)

# Payload order must not change the verdict: the same pair listed newest-first must behave identically.
Assert-GatePasses 'Older run failed, newer green, listed newest first' (
    $others + @((New-CheckRun 'Desktop Build' 'completed' 'success' -Id 200), (New-CheckRun 'Desktop Build' 'completed' 'failure' -Id 100))
)

# The shape observed on the real commits/<sha>/check-runs endpoint: no run_attempt at all, and both
# runs of a name sharing a start time, so only the id tells them apart.
Assert-GateBlocks 'Newer run not green, older green, same start time' (
    $others + @(
        [pscustomobject]@{ name = 'Desktop Build'; status = 'in_progress'; conclusion = $null; id = 300; started_at = '2026-12-17T02:18:26Z' },
        [pscustomobject]@{ name = 'Desktop Build'; status = 'completed'; conclusion = 'success'; id = 100; started_at = '2026-12-17T02:18:26Z' }
    )
) 'in_progress'

Assert-GateBlocks 'Newer run not green by start time, older green' (
    $others + @(
        [pscustomobject]@{ name = 'Desktop Build'; status = 'completed'; conclusion = 'success'; id = 300; started_at = '2026-12-17T02:17:50Z' },
        [pscustomobject]@{ name = 'Desktop Build'; status = 'completed'; conclusion = 'action_required'; id = 100; started_at = '2026-12-17T02:18:26Z' }
    )
) 'action_required'

Assert-GatePasses 'Newer run green by start time, older failed' (
    $others + @(
        [pscustomobject]@{ name = 'Desktop Build'; status = 'completed'; conclusion = 'failure'; id = 300; started_at = '2026-12-17T02:17:50Z' },
        [pscustomobject]@{ name = 'Desktop Build'; status = 'completed'; conclusion = 'success'; id = 100; started_at = '2026-12-17T02:18:26Z' }
    )
)

# A re-run that has not finished yet is not a pass, even when the superseded attempt was green.
Assert-GateBlocks 'Green attempt superseded by a queued re-run' (
    $others + @((New-CheckRun 'Desktop Build' 'completed' 'success' -Id 100 -StartedAt '2026-12-17T02:17:50Z'), (New-CheckRun 'Desktop Build' 'queued' $null -Id 200 -StartedAt '2026-12-17T02:18:26Z'))
) 'queued'

# Parsing: the API payload shape the gate consumes (one object per line, as `gh api --jq` emits).
$payload = @(
    '{"name":".NET 11 Build & Test","status":"completed","conclusion":"success"}',
    '{"name":"Desktop Build","status":"completed","conclusion":"success"}',
    '{"name":"React Lint, Test & Build","status":"completed","conclusion":"success"}',
    '{"name":"UI Accessibility & Visual Regression","status":"completed","conclusion":"success"}'
) | ForEach-Object { $_ | ConvertFrom-Json }
Assert-GatePasses 'Green check-run payload' @($payload)

# The gate is driven by the CI job names, so a rename must be caught here rather than in a release run.
$ciWorkflow = [IO.Path]::Combine($PSScriptRoot, '..', 'workflows', 'ci.yml')
$workflow = Get-Content -Raw $ciWorkflow
$jobNames = @([regex]::Matches($workflow, '(?m)^    name:\s*(.+?)\s*$') | ForEach-Object { $_.Groups[1].Value })
if ($jobNames.Count -eq 0) { throw "No jobs found in $ciWorkflow; the coverage check below cannot prove anything." }
foreach ($name in $required) {
    $escaped = [regex]::Escape($name)
    if ($workflow -notmatch "(?m)^\s+name:\s*$escaped\s*$") { throw "Required check '$name' is no longer a job name in ci.yml." }
}

# Coverage: a job added to ci.yml must join RequiredChecks, or releases would run un-gated while CI
# still reads green. Set equality (not just 'every required name exists') is what keeps the gate honest.
if ($jobNames.Count -ne $required.Count) {
    throw "ci.yml has $($jobNames.Count) jobs ($($jobNames -join ', ')) but the release gate requires $($required.Count) ($($required -join ', ')). Keep both lists identical."
}
foreach ($name in $jobNames) {
    if ($required -cnotcontains $name) { throw "The ci.yml job '$name' is not required by the release gate; add it to RequiredChecks in Assert-ReleaseChecksGreen.ps1 and here." }
}

# Issue 1080: a tested gate is worth nothing if the release no longer calls it, so read the call site too.
# Every rule is also run on a copy of the workflow with that line removed, commented out or changed.
function Get-ReleaseGateCallSiteFailures {
    param([string]$Workflow)
    $text = $Workflow -replace '\r\n', "`n"
    if ($text -notmatch '(?m)^permissions:\n(?:  .*\n)*?  checks: read[ \t]*$') {
        "the workflow permissions lack 'checks: read', which the gate needs to read the check runs"
    }
    $steps = @([regex]::Split($text, '(?m)^(?=      - )'))
    $gate = -1
    $signing = -1
    for ($i = 0; $i -lt $steps.Count; $i++) {
        if ($gate -lt 0 -and $steps[$i] -match '(?m)^ +& \./\.github/scripts/Assert-ReleaseChecksGreen\.ps1[ \t]*$') { $gate = $i }
        if ($signing -lt 0 -and $steps[$i] -match '^      - name: Prepare code signing[ \t]*\n') { $signing = $i }
    }
    if ($gate -lt 0) { 'no step calls Assert-ReleaseChecksGreen.ps1'; return }
    if ($steps[$gate] -notmatch "(?m)^        if: startsWith\(github\.ref, 'refs/tags/v'\)[ \t]*$") { 'the gate step does not run on every v* tag' }
    if ($steps[$gate] -match '(?m)^        continue-on-error:') { 'the gate step ignores its own failure' }
    if ($signing -lt 0) { "no 'Prepare code signing' step was found to compare the order with" }
    elseif ($signing -lt $gate) { 'the gate runs after the signing certificate is loaded' }
}

$releaseWorkflow = Get-Content -Raw ([IO.Path]::Combine($PSScriptRoot, '..', 'workflows', 'release-desktop.yml'))
$callSiteFailures = @(Get-ReleaseGateCallSiteFailures -Workflow $releaseWorkflow)
if ($callSiteFailures.Count -gt 0) { throw "release-desktop.yml must run the release gate: $($callSiteFailures -join '; ')" }
foreach ($mutation in @(
    @{ Name = 'gate call removed'; Pattern = '(?m)^\s*& \./\.github/scripts/Assert-ReleaseChecksGreen\.ps1.*$'; Replacement = '' },
    @{ Name = 'gate call commented out'; Pattern = '& \./\.github/scripts/Assert-ReleaseChecksGreen\.ps1'; Replacement = '# $0' },
    @{ Name = 'checks permission removed'; Pattern = '(?m)^  checks: read.*$'; Replacement = '' },
    @{ Name = 'gate no longer runs on tags'; Pattern = "(?m)^(      - name: Require green CI on the tagged commit\r?\n        if: ).*$"; Replacement = '$1false' },
    @{ Name = 'gate failure ignored'; Pattern = "(?m)^(      - name: Require green CI on the tagged commit\r?\n)"; Replacement = "`$1        continue-on-error: true`n" },
    @{ Name = 'gate after the signing certificate'; Pattern = '(?m)^      - name: Require green CI on the tagged commit'; Replacement = "      - name: Prepare code signing`n        run: echo early`n`n`$0" }
)) {
    $mutated = [regex]::Replace($releaseWorkflow, $mutation.Pattern, $mutation.Replacement)
    if ($mutated -ceq $releaseWorkflow) { throw "The '$($mutation.Name)' mutation changed nothing; update this test with the workflow." }
    if (@(Get-ReleaseGateCallSiteFailures -Workflow $mutated).Count -eq 0) { throw "The call-site check did not notice: $($mutation.Name)." }
}

Write-Output 'Release CI gate tests passed: green proceeds; failed, missing, pending, queued, non-success and not-green newest attempts block; the required set must equal the ci.yml job set; release-desktop.yml runs the gate on tags, before signing.'
