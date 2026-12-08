# Guards the ci.yml push trigger: every branch pattern the team uses must deliver
# head-SHA checks on its own, without relying on the pull_request event.
param(
    [string]$WorkflowPath = [IO.Path]::Combine($PSScriptRoot, '..', 'workflows', 'ci.yml')
)

$ErrorActionPreference = 'Stop'

$expectedPatterns = @('main', 'feat/**', 'fix/**', 'test/**', 'chore/**')

$lines = @(Get-Content -LiteralPath $WorkflowPath)
$pushIndex = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^\s{2}push:\s*$') { $pushIndex = $i; break }
}
if ($pushIndex -lt 0) { throw "No 'push:' trigger block found in $WorkflowPath." }

$branchesLine = $null
for ($i = $pushIndex + 1; $i -lt [Math]::Min($pushIndex + 5, $lines.Count); $i++) {
    if ($lines[$i] -match '^\s{4}branches:\s*(.+?)\s*$') { $branchesLine = $Matches[1]; break }
    if ($lines[$i] -match '^\s{2}\S') { break }
}
if (-not $branchesLine) { throw "No inline 'branches:' list found under the push trigger in $WorkflowPath." }

$patterns = @($branchesLine.Trim().TrimStart('[').TrimEnd(']') -split ',' | ForEach-Object { $_.Trim().Trim("'", '"') } | Where-Object { $_ })
foreach ($expected in $expectedPatterns) {
    if ($patterns -notcontains $expected) {
        throw "The ci.yml push trigger is missing '$expected'; it lists '$($patterns -join ', ')'."
    }
}

Write-Output "CI workflow trigger tests passed: push trigger covers $($patterns -join ', ')."
