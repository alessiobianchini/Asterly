param(
    [AllowEmptyCollection()]
    [string[]]$Paths = @()
)

function Get-CiSuiteSelection {
    param(
        [AllowEmptyCollection()]
        [string[]]$Paths = @()
    )

    $backend = $false
    $web = $false
    $e2e = $false
    $uiAudit = $false
    $desktop = $false
    $runAll = $false
    $reasons = [System.Collections.Generic.List[string]]::new()

    if ($null -eq $Paths -or $Paths.Count -eq 0) {
        $runAll = $true
        $reasons.Add('No changed paths were available; running every CI suite.')
    }

    foreach ($originalPath in $Paths) {
        if ([string]::IsNullOrWhiteSpace($originalPath)) {
            $runAll = $true
            $reasons.Add('An empty changed path was reported; running every CI suite.')
            continue
        }

        $path = $originalPath.Trim().Replace('\', '/') -replace '^\./', ''

        if ($path -match '^\.github/' -or
            $path -match '^eng/' -or
            $path -match '^(?:Directory\.(?:Build|Packages)\.(?:props|targets)|global\.json|MAFBot\.sln|NuGet\.Config|\.editorconfig)$' -or
            $path -match '^\.config/dotnet-tools\.json$' -or
            $path -match '^src/[^/]+/[^/]+\.csproj$' -or
            $path -match '^src/mafbot-web/(?:package\.json|pnpm-lock\.yaml|vite\.config\.[^/]+|tsconfig\.[^/]+)$') {
            $runAll = $true
            $reasons.Add("Shared configuration or workflow path '$path'; running every CI suite.")
            continue
        }

        if ($path -match '^installer/' -or $path -match '^src/MAFBot\.Desktop/') {
            $runAll = $true
            $reasons.Add("Desktop or installer path '$path'; running every CI suite, including the Desktop build.")
            continue
        }

        if ($path -match '^src/(?:MAFBot\.Api|MAFBot\.ServiceDefaults|MAFBot\.AppHost)/') {
            $backend = $true
            $e2e = $true
            $desktop = $true
            $reasons.Add("Backend or service-host path '$path'; running backend, end-to-end, and Desktop build suites.")
            continue
        }

        if ($path -match '^tests/MAFBot\.Desktop\.Tests/') {
            $desktop = $true
            $reasons.Add("Desktop test path '$path'; running the Desktop build and tests.")
            continue
        }

        if ($path -match '^tests/MAFBot\.Api\.Tests/') {
            $backend = $true
            $reasons.Add("Backend test path '$path'; running backend tests.")
            continue
        }

        if ($path -match '^src/mafbot-web/src/.+\.(?:test|spec)\.[cm]?[jt]sx?$') {
            $web = $true
            $reasons.Add("Frontend unit-test path '$path'; running the web suite.")
            continue
        }

        if ($path -match '^src/mafbot-web/src/') {
            $web = $true
            $e2e = $true
            $uiAudit = $true
            $reasons.Add("Frontend source path '$path'; running web, end-to-end, and UI audit suites.")
            continue
        }

        if ($path -match '^src/mafbot-web/(?:e2e/)?snapshots/' -or
            $path -match '^src/mafbot-web/playwright\.audit\.config\.[^/]+$') {
            $uiAudit = $true
            $reasons.Add("Accessibility or visual-regression path '$path'; running the UI audit suite.")
            continue
        }

        if ($path -match '^src/mafbot-web/e2e/' -or $path -match '^src/mafbot-web/playwright\.config\.[^/]+$') {
            $e2e = $true
            $reasons.Add("End-to-end test path '$path'; running the end-to-end suite.")
            continue
        }

        if ($path -match '^src/mafbot-web/') {
            $web = $true
            $e2e = $true
            $uiAudit = $true
            $reasons.Add("Unclassified web path '$path'; running every web suite.")
            continue
        }

        $runAll = $true
        $reasons.Add("Unclassified path '$path'; running every CI suite because its impact is uncertain.")
    }

    if ($runAll) {
        $backend = $true
        $web = $true
        $e2e = $true
        $uiAudit = $true
        $desktop = $true
    }

    [pscustomobject]@{
        Backend = $backend
        Web = $web
        E2E = $e2e
        UiAudit = $uiAudit
        Desktop = $desktop
        RunAll = $runAll
        Reasons = @($reasons | Select-Object -Unique)
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Get-CiSuiteSelection -Paths $Paths | ConvertTo-Json -Depth 4 -Compress
}
