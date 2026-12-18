$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'select-ci-suites.ps1')

function Assert-SuiteSelection {
    param(
        [string]$Name,
        [string[]]$Paths,
        [string[]]$ExpectedSuites,
        [bool]$ExpectedFull = $false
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
}

Assert-SuiteSelection 'API change' @('src/Asterly.Api/Endpoints/RoomsEndpoints.cs') @('backend', 'e2e', 'desktop')
Assert-SuiteSelection 'Windows API path' @('src\Asterly.Api\Endpoints\RoomsEndpoints.cs') @('backend', 'e2e', 'desktop')
Assert-SuiteSelection 'Frontend component change' @('src/asterly-web/src/pages/ChatPage.tsx') @('web', 'e2e', 'uiAudit')
Assert-SuiteSelection 'Browser flow change' @('src/asterly-web/e2e/flows.spec.ts') @('e2e')
Assert-SuiteSelection 'Performance spec change' @('src/asterly-web/e2e/perf.spec.ts') @('e2e', 'uiAudit')
Assert-SuiteSelection 'UI audit spec change' @('src/asterly-web/e2e/ui.spec.ts') @('uiAudit')
Assert-SuiteSelection 'Visual baseline change' @('src/asterly-web/e2e/snapshots/ChatPage.png') @('uiAudit')
Assert-SuiteSelection 'Frontend unit test change' @('src/asterly-web/src/api/client.test.ts') @('web')
Assert-SuiteSelection 'Service defaults change' @('src/Asterly.ServiceDefaults/Extensions.cs') @('backend', 'e2e', 'desktop')
Assert-SuiteSelection 'Desktop change' @('src/Asterly.Desktop/TrayApplicationContext.cs') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Desktop test change' @('tests/Asterly.Desktop.Tests/UpdateVerifierTests.cs') @('desktop')
Assert-SuiteSelection 'Backend test change' @('tests/Asterly.Api.Tests/RoomsTests.cs') @('backend')
Assert-SuiteSelection 'Installer change' @('installer/build-standalone.ps1') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Shared workflow change' @('.github/workflows/ci.yml') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Release workflow change' @('.github/workflows/release-desktop.yml') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Lockfile change' @('src/asterly-web/pnpm-lock.yaml') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Unknown path' @('misc/new-tooling/config.bin') @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true
Assert-SuiteSelection 'Empty diff' @() @('backend', 'web', 'e2e', 'uiAudit', 'desktop') -ExpectedFull $true

$cliSelection = (& (Join-Path $PSScriptRoot 'select-ci-suites.ps1') -Paths @('src/Asterly.Api/Endpoints/RoomsEndpoints.cs') | ConvertFrom-Json)
if (-not $cliSelection.Backend -or -not $cliSelection.E2E -or -not $cliSelection.Desktop -or $cliSelection.Web -or $cliSelection.UiAudit) {
    throw 'The selector command-line output did not match the API path selection.'
}

Write-Output 'CI suite selection tests passed.'
