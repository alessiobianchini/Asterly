$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'select-ci-suites.ps1')

function Assert-SuiteSelection {
    param(
        [string]$Name,
        [string[]]$Paths,
        [string[]]$ExpectedSuites,
        [bool]$ExpectedFull = $false,
        [bool]$ExpectedPackage = $false
    )

    $selection = Get-CiSuiteSelection -Paths $Paths
    $actualSuites = @('backend', 'web', 'e2e', 'uiAudit', 'desktop') | Where-Object { $selection.$_ }
    $actual = $actualSuites -join ','
    $expected = $ExpectedSuites -join ','
    if ($actual -cne $expected) {
        throw "$Name selected '$actual'; expected '$expected'."
    }
    if ($selection.RunAll -ne $ExpectedFull) {
        throw "$Name RunAll was '$($selection.RunAll)'; expected '$ExpectedFull'."
    }
    if ($selection.Package -ne $ExpectedPackage) {
        throw "$Name Package was '$($selection.Package)'; expected '$ExpectedPackage'."
    }
}

Assert-SuiteSelection 'API change' @('src/Asterly.Api/Endpoints/RoomsEndpoints.cs') @('backend', 'e2e', 'desktop')
Assert-SuiteSelection 'Windows API path' @('src\Asterly.Api\Endpoints\RoomsEndpoints.cs') @('backend', 'e2e', 'desktop')
Assert-SuiteSelection 'Frontend component change' @('src/asterly-web/src/pages/ChatPage.tsx') @('web', 'e2e', 'uiAudit')
Assert-SuiteSelection 'Browser flow change' @('src/asterly-web/e2e/flows.spec.ts') @('e2e')
Assert-SuiteSelection 'Performance spec change' @('src/asterly-web/e2e/perf.spec.ts') @('e2e', 'uiAudit')
Assert-SuiteSelection 'UI audit spec change' @('src/asterly-web/e2e/ui.spec.ts') @('uiAudit')
Assert-SuiteSelection 'Endpoint key status spec change' @('src/asterly-web/e2e/endpoint-key-status.spec.ts') @('uiAudit')
Assert-SuiteSelection 'Nested audit spec change' @('src/asterly-web/e2e/nested/endpoint-key-status.spec.ts') @('uiAudit')
Assert-SuiteSelection 'Visual baseline change' @('src/asterly-web/e2e/snapshots/ChatPage.png') @('uiAudit')
Assert-SuiteSelection 'Frontend unit test change' @('src/asterly-web/src/api/client.test.ts') @('web')
Assert-SuiteSelection 'Service defaults change' @('src/Asterly.ServiceDefaults/Extensions.cs') @('backend', 'e2e', 'desktop')
Assert-SuiteSelection 'Desktop change' @('src/Asterly.Desktop/TrayApplicationContext.cs') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Desktop test change' @('tests/Asterly.Desktop.Tests/UpdateVerifierTests.cs') @('desktop')
Assert-SuiteSelection 'Backend test change' @('tests/Asterly.Api.Tests/RoomsTests.cs') @('backend')
Assert-SuiteSelection 'Installer change' @('installer/build-standalone.ps1') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true
Assert-SuiteSelection 'Shared workflow change' @('.github/workflows/ci.yml') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true
Assert-SuiteSelection 'Release workflow change' @('.github/workflows/release-desktop.yml') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true
Assert-SuiteSelection 'Lockfile change' @('src/asterly-web/pnpm-lock.yaml') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Desktop project change' @('src/Asterly.Desktop/Asterly.Desktop.csproj') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true
Assert-SuiteSelection 'Inno Setup install change' @('.github/scripts/Install-InnoSetup.ps1') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true
Assert-SuiteSelection 'Installer change after another path' @('src/asterly-web/src/pages/ChatPage.tsx', 'installer/Asterly.iss') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true
Assert-SuiteSelection 'Unknown path' @('misc/new-tooling/config.bin') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Empty diff' @() @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true -ExpectedPackage $true

# Issue 1081: selecting the packaging suite only helps while a CI step acts on it.
$ciWorkflowText = Get-Content -Raw (Join-Path $PSScriptRoot '../workflows/ci.yml')
if ($ciWorkflowText -notmatch "(?m)^        if: steps\.suites\.outputs\.package == 'true'\r?\n        shell: pwsh\r?\n        run: \|\r?\n(?:          .*\r?\n)*?          & \./installer/build-standalone\.ps1\b") {
    throw 'ci.yml no longer runs installer/build-standalone.ps1 when the packaging suite is selected.'
}

# Every browser spec must be collected by a suite this selector actually runs. Issue 783 was a spec that
# matched only the audit config while the selector routed its path to the end-to-end job, which collects
# flows.spec.ts only, so CI reported green on a diff whose tests never executed.
$webE2EDirectory = Join-Path $PSScriptRoot '../../src/asterly-web/e2e'
$auditConfigPath = Join-Path $PSScriptRoot '../../src/asterly-web/playwright.audit.config.ts'
$e2eConfigPath = Join-Path $PSScriptRoot '../../src/asterly-web/playwright.config.ts'
$auditMatch = Select-String -LiteralPath $auditConfigPath -Pattern "(?m)^\s*testMatch:\s*/(.+?)/,\s*$"
$e2eMatch = Select-String -LiteralPath $e2eConfigPath -Pattern "(?m)^\s*testMatch:\s*'([^']+)',\s*$"
if (-not $auditMatch) { throw "No regex testMatch was found in $auditConfigPath." }
if (-not $e2eMatch) { throw "No quoted testMatch was found in $e2eConfigPath." }
$auditPattern = $auditMatch.Matches[0].Groups[1].Value
$e2eSpecName = $e2eMatch.Matches[0].Groups[1].Value
# The audit config's testMatch is unanchored and its testDir is crawled recursively, so a spec below any
# depth inside e2e/ is executed by that job. Scan recursively and route the same relative path the selector
# would see, otherwise a nested spec escapes this guard exactly as issue 791 describes.
$webE2EBase = (Resolve-Path -LiteralPath $webE2EDirectory).Path.TrimEnd('\', '/')
$browserSpecs = @(Get-ChildItem -LiteralPath $webE2EBase -Filter '*.spec.ts' -Recurse)
if ($browserSpecs.Count -eq 0) { throw "No browser specs were found under $webE2EDirectory." }
foreach ($spec in $browserSpecs) {
    $relativePath = $spec.FullName.Substring($webE2EBase.Length).TrimStart('\', '/') -replace '\\', '/'
    $specPath = 'src/asterly-web/e2e/' + $relativePath
    $selection = Get-CiSuiteSelection -Paths @($specPath)
    $inAuditSuite = $relativePath -match $auditPattern
    $inE2ESuite = $spec.Name -like $e2eSpecName
    if (-not $inAuditSuite -and -not $inE2ESuite) {
        throw "Browser spec $specPath is collected by neither Playwright config, so no suite runs it."
    }
    if ($inAuditSuite -and -not $selection.UiAudit) {
        throw "Browser spec $specPath runs in the UI audit suite but the selector did not select it."
    }
    if ($inE2ESuite -and -not $selection.E2E) {
        throw "Browser spec $specPath runs in the end-to-end suite but the selector did not select it."
    }
}

$cliSelection = (& (Join-Path $PSScriptRoot 'select-ci-suites.ps1') -Paths @('src/Asterly.Api/Endpoints/RoomsEndpoints.cs') | ConvertFrom-Json)
if (-not $cliSelection.Backend -or -not $cliSelection.E2E -or -not $cliSelection.Desktop -or $cliSelection.Web -or $cliSelection.UiAudit) {
    throw 'The selector command-line output did not match the API path selection.'
}

Write-Output 'CI suite selection tests passed.'
