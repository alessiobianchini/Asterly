# Issue 707. Guards the Aspire CLI install path in the backend job.
# The job used to fetch the CLI with `dotnet tool install Aspire.Cli --version 17.0.0`: a version-only
# string that Assert-ActionPins.ps1 cannot see (it inspects `uses:` lines only), so nothing in CI proved
# the executed bytes were the published ones. This test fails if that bare install comes back, if the
# integrity record and the tool manifest drift apart, or if the hash comparison is ever weakened.
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..'))
$workflowPath = Join-Path $repoRoot '.github\workflows\ci.yml'
$installerPath = Join-Path $PSScriptRoot 'Install-AspireCli.ps1'
$recordPath = Join-Path $repoRoot '.github\aspire-cli-integrity.json'
$manifestPath = Join-Path $repoRoot '.config\dotnet-tools.json'

$problems = [System.Collections.Generic.List[string]]::new()
function Assert-True([bool]$condition, [string]$message) {
    if (-not $condition) { $script:problems.Add($message) }
}

foreach ($p in @($workflowPath, $installerPath, $recordPath, $manifestPath)) {
    Assert-True (Test-Path -LiteralPath $p) "Expected file is missing: $p"
}
if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host "::error::$_" }
    throw "Aspire CLI integrity tests failed ($($problems.Count) problem(s))."
}

# 1. The backend job installs the CLI through the verified path, never a bare version fetch.
$ciLines = Get-Content -LiteralPath $workflowPath
$bareIndex = [Array]::FindIndex($ciLines, [Predicate[string]] { $args[0] -match 'dotnet\s+tool\s+install\s+Aspire\.Cli' })
Assert-True ($bareIndex -lt 0) "ci.yml still installs Aspire.Cli inline on line $(if ($bareIndex -ge 0) { $bareIndex + 1 } else { '?' }): the bytes CI runs are then unverified. Call .github/scripts/Install-AspireCli.ps1 instead."
Assert-True (@($ciLines | Where-Object { $_ -match 'Install-AspireCli\.ps1' }).Count -gt 0) 'ci.yml does not call .github/scripts/Install-AspireCli.ps1, so the pin check is not wired into the job.'

# 2. The installer never trusts an unverified source: it must verify before installing, and install
#    with --source pointed at the locally verified packages.
$installer = ((Get-Content -LiteralPath $installerPath | Where-Object { $_ -notmatch '^\s*#' }) -join "`n")
$order = @(
    'dotnet nuget verify',
    'Get-FileHash',
    'dotnet tool install'
)
$positions = $order | ForEach-Object { $i = $installer.IndexOf($_); if ($i -lt 0) { throw "Install-AspireCli.ps1 no longer contains '$_'." } ; $i }
Assert-True ($positions[0] -lt $positions[2] -and $positions[1] -lt $positions[2]) 'Install-AspireCli.ps1 installs before it verifies; verification must gate the install.'
$installLine = ($installer -split "`n" | Where-Object { $_ -match 'dotnet tool install' } | Select-Object -First 1)
Assert-True ($installLine -match '--source') "The install line lost its hermetic source ($($installLine.Trim())): without --source a cached or fallback-feed package can be installed unverified."

# 2b. 'aspire setup' reads ASPIRE_HOME from the process environment and fails its own layout validation
#     (exit 6) if it is only exported afterwards through GITHUB_ENV. It must be set before setup runs.
$setupIndex = $installer.IndexOf('setup --install-path')
$envIndex = $installer.IndexOf('$env:ASPIRE_HOME')
Assert-True ($setupIndex -ge 0) 'Install-AspireCli.ps1 no longer runs aspire setup; the backend job needs the extracted bundle.'
Assert-True ($envIndex -ge 0 -and $envIndex -lt $setupIndex) 'Install-AspireCli.ps1 sets ASPIRE_HOME only after aspire setup, which then fails layout validation with exit 6; export it into the process environment before the setup call.'

# 3. The committed record is exact: pinned version, 64-hex hashes, and it agrees with the tool manifest.
$record = Get-Content -Raw -LiteralPath $recordPath | ConvertFrom-Json
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
Assert-True ("$($record.version)" -match '^\d+\.\d+\.\d+$') "Integrity record version '$($record.version)' is not an exact x.y.z pin."
foreach ($package in @($record.packages)) {
    Assert-True ("$($package.sha256)" -match '^[0-9a-f]{64}$') "Package '$($package.id)' has a SHA-256 that is not 64 lowercase hex characters."
}
# The author certificate is not compared by name at install time (`dotnet nuget verify` validates the
# chain); it is the rotation reference for a human, so it must stay a real fingerprint.
Assert-True ("$($record.authorCertSha256)" -match '^[0-9a-fA-F]{64}$') 'Integrity record authorCertSha256 is not a 64-character hex fingerprint; fill it from the publisher certificate, do not leave a placeholder.'
$manifestVersion = "$($manifest.tools.'aspire.cli'.version)"
Assert-True ($manifestVersion -eq "$($record.version)") "Tool manifest pins aspire.cli $manifestVersion but the integrity record pins $($record.version); they must be bumped together."

# 4. The comparator itself is still hostile: tampered, missing and malformed hashes must all be rejected.
. $installerPath
$base = [pscustomobject]@{
    version  = '17.0.0'
    packages = @([pscustomobject]@{ id = 'Aspire.Cli'; sha256 = ('a' * 64) })
}
$good = @{ 'aspire.cli' = ('a' * 64) }
Assert-True ((Get-IntegrityFailures -Record $base -Observed $good).Count -eq 0) 'A matching hash must pass; the comparator is rejecting valid input.'
$tampered = @{ 'aspire.cli' = ('b' * 64) }
Assert-True ((Get-IntegrityFailures -Record $base -Observed $tampered).Count -eq 1) 'A tampered package hash must be reported exactly once; a silent pass here is the #707 vulnerability.'
$absent = @{}
Assert-True ((Get-IntegrityFailures -Record $base -Observed $absent).Count -eq 1) 'A package that was never downloaded must block the install.'
$malformed = [pscustomobject]@{ version = '17.0.0'; packages = @([pscustomobject]@{ id = 'Aspire.Cli'; sha256 = '' }) }
Assert-True ((Get-IntegrityFailures -Record $malformed -Observed $good).Count -eq 1) 'An empty SHA-256 in the record must fail closed, not skip the check.'
$floating = [pscustomobject]@{ version = '17.*'; packages = @([pscustomobject]@{ id = 'Aspire.Cli'; sha256 = ('a' * 64) }) }
Assert-True ((Get-IntegrityFailures -Record $floating -Observed $good).Count -eq 1) 'A floating version in the record must be rejected.'

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host "::error::$_" }
    throw "Aspire CLI integrity tests failed ($($problems.Count) problem(s))."
}
Write-Host 'Aspire CLI integrity tests passed: the backend job installs Aspire.Cli only from SHA-256- and signature-verified packages, and the record cannot drift from the tool manifest.'
exit 0
