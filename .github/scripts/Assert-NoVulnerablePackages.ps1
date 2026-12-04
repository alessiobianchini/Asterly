param(
    [Parameter(Mandatory)]
    [string[]]$Projects
)

# Fails when any restored NuGet package (direct or transitive) has a High or Critical advisory.
# Lower-severity findings are printed as warnings. Projects must be restored first.
$ErrorActionPreference = 'Stop'
$blocking = @('High', 'Critical')
$failures = [System.Collections.Generic.List[string]]::new()

foreach ($project in $Projects) {
    $json = dotnet list $project package --vulnerable --include-transitive --format json
    if ($LASTEXITCODE -ne 0) { throw "dotnet list package failed for '$project'." }
    $report = ($json -join "`n") | ConvertFrom-Json
    foreach ($proj in @($report.projects)) {
        foreach ($framework in @($proj.frameworks)) {
            foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
                foreach ($vulnerability in @($package.vulnerabilities)) {
                    if (-not $vulnerability) { continue }
                    $line = "$($package.id) $($package.resolvedVersion) [$($vulnerability.severity)] $($vulnerability.advisoryurl) ($($proj.path), $($framework.framework))"
                    if ($blocking -contains $vulnerability.severity) {
                        $failures.Add($line)
                    } else {
                        Write-Host "::warning::Vulnerable package: $line"
                    }
                }
            }
        }
    }
}

if ($failures.Count -gt 0) {
    $failures | Select-Object -Unique | ForEach-Object { Write-Host "::error::Vulnerable package: $_" }
    throw "Found $($failures.Count) High or Critical NuGet advisories."
}
Write-Host 'No High or Critical NuGet advisories found.'
