param(
    [string]$Repo = $env:GITHUB_REPOSITORY,
    [string]$Sha = $env:GITHUB_SHA,
    [string[]]$RequiredChecks = @(
        '.NET 11 Build & Test',
        'Desktop Build',
        'React Lint, Test & Build',
        'UI Accessibility & Visual Regression'
    )
)

# Release gate: a tag may only ship when every required CI check completed with 'success' on that
# exact commit. Fails closed - a check that is missing, still queued or in progress, or completed
# with any other conclusion (failure, cancelled, timed out, skipped, neutral) blocks the release.
# When a name has several attempts on the commit, the newest one decides (see Get-GreenCheckFailures).
$ErrorActionPreference = 'Stop'

function Get-RunAttempt {
    param($Run)
    # Fixtures may omit the field; a missing attempt means the first (and only) attempt.
    if ($null -eq $Run.run_attempt) { return 1 }
    return [int]$Run.run_attempt
}

function Get-RecencyKey {
    param($Run)
    # Data-derived recency, never payload order: attempt number, then start time (ISO-8601 UTC sorts
    # correctly as text), then the check-run id. Observed on repos/<repo>/commits/<sha>/check-runs the
    # commits endpoint sends no run_attempt at all and lists runs newest-id-first, so id is the key
    # that actually decides and array position would decide it wrongly.
    return @(
        (Get-RunAttempt $Run),
        [string]$Run.started_at,
        [long]$Run.id
    )
}

function Compare-RecencyKey {
    param([object[]]$Left, [object[]]$Right)
    # 1 when $Left is the newer run, -1 when older, 0 when the data cannot tell them apart.
    $attempts = @([int]$Left[0], [int]$Right[0])
    if ($attempts[0] -ne $attempts[1]) { if ($attempts[0] -gt $attempts[1]) { return 1 } else { return -1 } }

    $times = @([string]$Left[1], [string]$Right[1])
    if ($times[0] -ne $times[1]) { if ([string]::CompareOrdinal($times[0], $times[1]) -gt 0) { return 1 } else { return -1 } }

    $ids = @([long]$Left[2], [long]$Right[2])
    if ($ids[0] -ne $ids[1]) { if ($ids[0] -gt $ids[1]) { return 1 } else { return -1 } }

    return 0
}

function Get-GreenCheckFailures {
    param(
        [object[]]$CheckRuns,
        [string[]]$Checks
    )

    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($name in $Checks) {
        $runs = @($CheckRuns | Where-Object { $_.name -ceq $name })
        if ($runs.Count -eq 0) {
            $failures.Add("Required check '$name' did not run on commit $Sha.")
            continue
        }

        # One commit can carry several runs of the same job name (a re-run or a second workflow run
        # such as the weekly schedule). Only the newest attempt describes the commit as it stands, so
        # judging an older attempt would block a tag that is genuinely green. Newest is decided by the
        # run's own data (Get-RecencyKey), which keeps the verdict identical for any payload order.
        $newest = $runs[0]
        $newestKey = Get-RecencyKey $newest
        for ($i = 1; $i -lt $runs.Count; $i++) {
            $key = Get-RecencyKey $runs[$i]
            if ((Compare-RecencyKey $key $newestKey) -gt 0) {
                $newestKey = $key
                $newest = $runs[$i]
            }
        }

        if ($newest.status -ceq 'completed' -and $newest.conclusion -ceq 'success') { continue }

        # The commits endpoint may report no attempt number, so the message states what it can prove:
        # the verdict came from the newest of several runs, not which attempt number it was.
        $attempts = if ($runs.Count -gt 1) { ", newest of $($runs.Count) runs on this commit" } else { '' }
        $detail = "$($newest.status)/$($newest.conclusion)$attempts"
        if ($newest.status -cne 'completed') {
            $detail += ' - still running when the tag was made; re-run the release job once CI on this commit is green'
        }
        $failures.Add("Required check '$name' is not green on commit $Sha ($detail).")
    }
    return $failures
}

function Get-CheckRunsFromApi {
    param(
        [string]$Repository,
        [string]$CommitSha
    )

    # stderr is captured so a 403 (a job token without a checks read scope) shows its exact body.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $lines = @(gh api "repos/$Repository/commits/$CommitSha/check-runs" --paginate --jq '.check_runs[]' 2>&1)
    $exit = $LASTEXITCODE
    $ErrorActionPreference = $previous
    $global:LASTEXITCODE = 0
    if ($exit -ne 0) {
        $detail = ($lines | ForEach-Object { "$_" }) -join ' '
        throw "Unable to read check runs for $CommitSha in $Repository (gh api exit $exit): $detail If this is a 403, the job token needs a read-only 'checks: read' permission under 'permissions:' in the workflow, which is a CI/CD change that requires maintainer approval."
    }
    return @($lines | Where-Object { $_ -is [string] -and -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json })
}

if ($MyInvocation.InvocationName -ne '.') {
    if ([string]::IsNullOrWhiteSpace($Repo) -or [string]::IsNullOrWhiteSpace($Sha)) {
        throw 'Repo and Sha are required (GITHUB_REPOSITORY / GITHUB_SHA provide them in CI).'
    }
    # Both values are interpolated into the API path, so they are validated rather than trusted:
    # an unexpected shape fails closed instead of probing an unintended endpoint.
    if ($Sha -notmatch '^[0-9a-fA-F]{40}$') { throw "Sha '$Sha' is not a 40-character commit SHA; refusing to query the API." }
    if ($Repo -notmatch '^[^/]+/[^/]+$') { throw "Repo '$Repo' is not in owner/name form; refusing to query the API." }
    $checkRuns = Get-CheckRunsFromApi -Repository $Repo -CommitSha $Sha

    $failures = @(Get-GreenCheckFailures -CheckRuns $checkRuns -Checks $RequiredChecks)
    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host "::error::$_" }
        throw "Release blocked: $($failures.Count) required CI check(s) are not green on $Sha."
    }

    Write-Host "Release gate passed: all $($RequiredChecks.Count) required checks are green on $Sha."
}
