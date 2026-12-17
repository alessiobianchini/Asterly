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

# Discovery must find every workflow file without matching a path separator into FullName: the lint
# and e2e jobs run on Linux, where a backslash pattern matched nothing and the check failed with
# 'no workflow files found' while the Windows job passed the same commit.
$repoRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..', '.'))
$discovered = @(Get-WorkflowFiles -RootPath $repoRoot)
$names = @($discovered | ForEach-Object { $_.Name })
foreach ($expected in @('ci.yml', 'release-desktop.yml', 'action.yml')) {
    if ($names -cnotcontains $expected) { throw "Discovery missed '$expected'; it found: $($names -join ', ')" }
}
# Not a fixed count: a workflow added later (for example codeql.yml) must not break this test, and a
# count alone would not notice a file that discovery skipped. Instead discovery is compared with an
# independent enumeration, so every YAML file under .github/workflows and .github/actions is covered.
foreach ($directory in @('workflows', 'actions')) {
    $expected = [IO.Path]::Combine($repoRoot, '.github', $directory)
    if (-not (Test-Path -LiteralPath $expected)) { continue }
    $all = @(Get-ChildItem -LiteralPath $expected -Recurse -File -Include '*.yml', '*.yaml')
    $missing = @($all | Where-Object { $discovered.FullName -notcontains $_.FullName })
    if ($missing.Count -gt 0) {
        throw "Discovery skipped $(($missing | ForEach-Object { $_.Name }) -join ', '); those action refs are unpoliced."
    }
}
if ($discovered.Count -lt 3) { throw "Discovery found only $($discovered.Count) workflow/action files: $($names -join ', ')" }

# Path reporting is normalised to '/' on both runners. The Linux form is exercised as data here, so
# no temp tree is created and nothing is written outside this repo.
$linux = Get-RepositoryRelativePath -RootPath '/home/runner/work/Asterly/Asterly' `
    -FilePath '/home/runner/work/Asterly/Asterly/.github/workflows/ci.yml'
if ($linux -cne '.github/workflows/ci.yml') { throw "Linux path reported as '$linux'." }
if ($linux -match '\\') { throw "Linux path kept a backslash: $linux" }

$separator = [IO.Path]::DirectorySeparatorChar
if ($separator -eq '\') {
    $windows = Get-RepositoryRelativePath -RootPath 'C:\work\Asterly' -FilePath 'C:\work\Asterly\.github\workflows\ci.yml'
    if ($windows -cne '.github/workflows/ci.yml') { throw "Windows path reported as '$windows'." }
}

# End-to-end on the files this branch actually ships: discovery plus rules, so broken discovery
# cannot hide an unpinned ref.
$repoFailures = @()
foreach ($file in $discovered) {
    $relative = Get-RepositoryRelativePath -RootPath $repoRoot -FilePath $file.FullName
    $repoFailures += @(Get-ActionPinFailures -FilePath $relative -Lines @(Get-Content -LiteralPath $file.FullName))
}
if ($repoFailures.Count -gt 0) { throw "This branch has unpinned action refs: $($repoFailures -join '; ')" }

Write-Output 'Action pin tests passed: mutable tags and uncommented SHA pins block; SHA plus version comment and local path refs pass; discovery and path reporting are separator-independent.'
