$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'select-ci-suites.ps1')

function Assert-SuiteSelection {
    param(
        [string]$Name,
        [string[]]$Paths,
        [string[]]$ExpectedSuites,
        [bool]$ExpectedFull = $false,
        [bool]$ExpectedPackaging = $false
    )

    $selection = Get-CiSuiteSelection -Paths $Paths
    $actualSuites = @('backend', 'web', 'e2e', 'uiAudit') | Where-Object { $selection.$_ }
    $actual = $actualSuites -join ','
    $expected = $ExpectedSuites -join ','
    if ($actual -cne $expected) {
        throw "$Name selected '$actual'; expected '$expected'."
    }
    if ($selection.RunAll -ne $ExpectedFull) {
        throw "$Name RunAll was '$($selection.RunAll)'; expected '$ExpectedFull'."
    }
    if ($selection.Packaging -ne $ExpectedPackaging) {
        throw "$Name Packaging was '$($selection.Packaging)'; expected '$ExpectedPackaging'."
    }
}

Assert-SuiteSelection 'API change' @('src/MAFBot.Api/Endpoints/RoomsEndpoints.cs') @('backend', 'e2e')
Assert-SuiteSelection 'Windows API path' @('src\MAFBot.Api\Endpoints\RoomsEndpoints.cs') @('backend', 'e2e')
Assert-SuiteSelection 'Frontend component change' @('src/mafbot-web/src/pages/ChatPage.tsx') @('web', 'e2e', 'uiAudit')
Assert-SuiteSelection 'Browser flow change' @('src/mafbot-web/e2e/flows.spec.ts') @('e2e')
Assert-SuiteSelection 'Visual baseline change' @('src/mafbot-web/e2e/snapshots/ChatPage.png') @('uiAudit')
Assert-SuiteSelection 'Frontend unit test change' @('src/mafbot-web/src/api/client.test.ts') @('web')
Assert-SuiteSelection 'Service defaults change' @('src/MAFBot.ServiceDefaults/Extensions.cs') @('backend', 'e2e')
Assert-SuiteSelection 'Installer change' @('installer/build-standalone.ps1') @('backend', 'web', 'e2e', 'uiAudit') -ExpectedFull $true -ExpectedPackaging $true
Assert-SuiteSelection 'Shared workflow change' @('.github/workflows/ci.yml') @('backend', 'web', 'e2e', 'uiAudit') -ExpectedFull $true
Assert-SuiteSelection 'Release workflow change' @('.github/workflows/release-desktop.yml') @('backend', 'web', 'e2e', 'uiAudit') -ExpectedFull $true -ExpectedPackaging $true
Assert-SuiteSelection 'Lockfile change' @('src/mafbot-web/pnpm-lock.yaml') @('backend', 'web', 'e2e', 'uiAudit') -ExpectedFull $true
Assert-SuiteSelection 'Unknown path' @('misc/new-tooling/config.bin') @('backend', 'web', 'e2e', 'uiAudit') -ExpectedFull $true
Assert-SuiteSelection 'Empty diff' @() @('backend', 'web', 'e2e', 'uiAudit') -ExpectedFull $true

$cliSelection = (& (Join-Path $PSScriptRoot 'select-ci-suites.ps1') -Paths @('src/MAFBot.Api/Endpoints/RoomsEndpoints.cs') | ConvertFrom-Json)
if (-not $cliSelection.Backend -or -not $cliSelection.E2E -or $cliSelection.Web -or $cliSelection.UiAudit) {
    throw 'The selector command-line output did not match the API path selection.'
}

Write-Output 'CI suite selection tests passed.'
