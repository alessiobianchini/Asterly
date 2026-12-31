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
    $package = $false
    $runAll = $false
    $reasons = [System.Collections.Generic.List[string]]::new()

    if ($null -eq $Paths -or $Paths.Count -eq 0) {
        $runAll = $true
        $package = $true
        $reasons.Add('No changed paths were available; running every CI suite.')
    }

    foreach ($originalPath in $Paths) {
        if ([string]::IsNullOrWhiteSpace($originalPath)) {
            $runAll = $true
            $reasons.Add('An empty changed path was reported; running every CI suite.')
            continue
        }

        $path = $originalPath.Trim().Replace('\', '/') -replace '^\./', ''

        # Issue 1081: the files that decide how the installer is built. Everything else is packaged by the weekly
        # full run, so an ordinary pull request does not pay for it.
        if ($path -match '^installer/' -or
            $path -match '^src/Asterly\.Desktop/[^/]+\.csproj$' -or
            $path -match '^\.github/workflows/(?:ci|release-desktop)\.yml$' -or
            $path -match '^\.github/scripts/Install-InnoSetup\.ps1$') {
            $package = $true
            $reasons.Add("Packaging path '$path'; building the installer.")
        }

        if ($path -match '^\.github/' -or
            $path -match '^eng/' -or
            $path -match '^(?:Directory\.(?:Build|Packages)\.(?:props|targets)|global\.json|Asterly\.sln|NuGet\.Config|\.editorconfig)$' -or
            $path -match '^\.config/dotnet-tools\.json$' -or
            $path -match '^src/[^/]+/[^/]+\.csproj$' -or
            $path -match '^src/asterly-web/(?:package\.json|pnpm-lock\.yaml|vite\.config\.[^/]+|tsconfig\.[^/]+)$') {
            $runAll = $true
            $reasons.Add("Shared configuration or workflow path '$path'; running every CI suite.")
            continue
        }

        if ($path -match '^installer/' -or $path -match '^src/Asterly\.Desktop/') {
            $runAll = $true
            $reasons.Add("Desktop or installer path '$path'; running every CI suite, including the Desktop build.")
            continue
        }

        if ($path -match '^src/(?:Asterly\.Api|Asterly\.ServiceDefaults|Asterly\.AppHost)/') {
            $backend = $true
            $e2e = $true
            $desktop = $true
            $reasons.Add("Backend or service-host path '$path'; running backend, end-to-end, and Desktop build suites.")
            continue
        }

        if ($path -match '^tests/Asterly\.Desktop\.Tests/') {
            $desktop = $true
            $reasons.Add("Desktop test path '$path'; running the Desktop build and tests.")
            continue
        }

        if ($path -match '^tests/Asterly\.Api\.Tests/') {
            $backend = $true
            $reasons.Add("Backend test path '$path'; running backend tests.")
            continue
        }

        if ($path -match '^src/asterly-web/src/.+\.(?:test|spec)\.[cm]?[jt]sx?$') {
            $web = $true
            $reasons.Add("Frontend unit-test path '$path'; running the web suite.")
            continue
        }

        if ($path -match '^src/asterly-web/src/') {
            $web = $true
            $e2e = $true
            $uiAudit = $true
            $reasons.Add("Frontend source path '$path'; running web, end-to-end, and UI audit suites.")
            continue
        }

        if ($path -match '^src/asterly-web/(?:e2e/)?snapshots/' -or
            $path -match '^src/asterly-web/playwright\.audit\.config\.[^/]+$') {
            $uiAudit = $true
            $reasons.Add("Accessibility or visual-regression path '$path'; running the UI audit suite.")
            continue
        }

        # perf.spec.ts is matched by playwright.audit.config.ts, so the UI audit job is the one that executes it.
        if ($path -match '^src/asterly-web/e2e/(?:.*/)?perf\.spec\.[cm]?[jt]s$') {
            $e2e = $true
            $uiAudit = $true
            $reasons.Add("Performance spec path '$path'; running the end-to-end and UI audit suites.")
            continue
        }

        # These specs are collected only by playwright.audit.config.ts, so without this rule the generic
        # end-to-end rule below selects a job that never runs them: CI goes green on a diff whose browser
        # tests never executed (see issue 783). Keep these names in sync with that config's testMatch.
        # The config's testMatch is unanchored and testDir is recursive, so allow any depth below e2e/
        # (see issue 791).
        if ($path -match '^src/asterly-web/e2e/(?:.*/)?(?:ui|endpoint-key-status)\.spec\.[cm]?[jt]s$') {
            $uiAudit = $true
            $reasons.Add("UI audit spec path '$path'; running the UI audit suite.")
            continue
        }

        if ($path -match '^src/asterly-web/e2e/' -or $path -match '^src/asterly-web/playwright\.config\.[^/]+$') {
            $e2e = $true
            $reasons.Add("End-to-end test path '$path'; running the end-to-end suite.")
            continue
        }

        if ($path -match '^src/asterly-web/') {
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
        Package = $package
        RunAll = $runAll
        Reasons = @($reasons | Select-Object -Unique)
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Get-CiSuiteSelection -Paths $Paths | ConvertTo-Json -Depth 4 -Compress
}
