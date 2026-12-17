$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Assert-ActionPins.ps1')

# Fixture-fed: what is under test is the checker's rules, not this repo's current pins (those are
# covered by running Assert-ActionPins.ps1 itself in CI).
function Assert-Blocks {
    param([string]$Name, [string[]]$Lines, [string]$ExpectedMessagePart)
    $failures = @(Get-ActionPinFailures -FilePath 'test.yml' -Lines $Lines)
    if ($failures.Count -eq 0) { throw "$Name must block, but the checker passed it." }
    $joined = $failures -join '; '
    if ($joined -notlike "*$ExpectedMessagePart*") { throw "$Name must name '$ExpectedMessagePart', got: $joined" }
}

function Assert-Passes {
    param([string]$Name, [string[]]$Lines)
    $failures = @(Get-ActionPinFailures -FilePath 'test.yml' -Lines $Lines)
    if ($failures.Count -gt 0) { throw "$Name must pass: $($failures -join '; ')" }
}

# AC1: a third-party action referenced by a mutable tag fails, naming file:line and the action.
Assert-Blocks 'Version tag ref' @(
    '      - name: Checkout',
    '        uses: actions/checkout@v7'
) 'actions/checkout'
Assert-Blocks 'Major tag ref' @('        uses: pnpm/action-setup@v6') 'mutable ref'

# A SHA pin with no version comment is unreadable and not what the issue asks for.
Assert-Blocks 'SHA pin without comment' @('        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1') 'version comment'

# The pinned form passes.
Assert-Passes 'SHA pin with comment' @(
    '      - name: Checkout',
    '        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1'
)
Assert-Passes 'SHA pin with comment and no leading dash' @(
    '        uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5   # v3'
)

# In-repo composite actions are path refs, not upstream code: they must not be flagged.
Assert-Passes 'Local path action' @('        uses: ./.github/actions/select-ci-suites')

# A step line that merely mentions `uses:` in prose must not be mistaken for a reference.
Assert-Passes 'No uses key' @(
    '          run: echo "this job uses caching"',
    '        - run: dotnet test'
)

Write-Output 'Action pin tests passed: mutable tags and uncommented SHA pins block; SHA plus version comment and local path refs pass.'
