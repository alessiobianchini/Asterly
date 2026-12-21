$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Assert-ReleaseSigningSecrets.ps1')
. (Join-Path $PSScriptRoot 'Assert-ReleaseSignerPinned.ps1')

# Fixture-fed: what is under test is the two release-signing rules, not this repo's secrets.
# Issue 588: a v* tag build used to 'exit 0' when the signing secrets were missing, so GitHub
# published binaries that clients then trusted, while docs/threat-model.md recorded that as
# accepted behaviour. Unsigned builds stay legal for workflow_dispatch only.

function Assert-Blocks {
    param([string]$Name, [string[]]$Failures, [string]$ExpectedMessagePart)
    if ($Failures.Count -eq 0) { throw "$Name must block, but the check passed it." }
    $joined = $Failures -join '; '
    if ($joined -notlike "*$ExpectedMessagePart*") { throw "$Name must name '$ExpectedMessagePart', got: $joined" }
}

function Assert-Passes {
    param([string]$Name, [string[]]$Failures)
    if ($Failures.Count -gt 0) { throw "$Name must pass: $($Failures -join '; ')" }
}

# --- Rule 1: the signing gate (reached only when a signing secret is missing) -------------------
Assert-Blocks 'Tag build without secrets' @(Get-SigningSecretsFailures -Ref 'refs/tags/v1.17.37') 'WINDOWS_SIGNING_CERT'
Assert-Passes 'Manual dispatch without secrets' @(Get-SigningSecretsFailures -Ref 'refs/heads/main')

# The ref form decides the rule, so a non-release ref must never be treated as a tag release.
if (Get-IsReleaseTagRef -Ref 'refs/heads/main') { throw "A branch ref must not count as a release tag." }
if (Get-IsReleaseTagRef -Ref 'refs/tags/notaversion') { throw "A tag without the vX.Y.Z shape must not count as a release tag." }
if (-not (Get-IsReleaseTagRef -Ref 'refs/tags/v1.17.37')) { throw "refs/tags/v1.17.37 must count as a release tag." }
if (-not (Get-IsReleaseTagRef -Ref 'refs/tags/v1.18.0-rc1')) { throw "A pre-release tag must still count as a release tag." }

# --- Rule 2: the built release must carry the pinned signer ----------------------------------------
$subject = 'CN=Asterly Release (self-signed)'
Assert-Blocks 'Tag build with an empty pin' @(Get-SignerPinFailures -PinnedSubject '' -Status 'Valid' -SignerSubject $subject) 'pinned'
Assert-Blocks 'Unsigned binary' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'NotSigned' -SignerSubject '') 'not signed'
Assert-Blocks 'Tampered binary' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'HashMismatch' -SignerSubject $subject) 'HashMismatch'
Assert-Blocks 'Signed by another publisher' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'Untrusted' -SignerSubject 'CN=Someone Else') 'publisher'
# The timestamp is what proves the signature predates the certificate's expiry, so its absence blocks.
Assert-Blocks 'Signed without a timestamp' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'Valid' -SignerSubject $subject -TimestampPresent $false) 'timestamp'
# The documented deployment signs with a self-signed certificate, which WinVerifyTrust reports as
# untrusted because no chain to a root exists on the build machine. That one case is tolerated, as
# installer/build-standalone.ps1 tolerates it today; anything else is not.
$selfSignedMessage = 'A certificate chain could not be built to a trusted root authority.'
Assert-Passes 'Self-signed release with matching subject' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'Untrusted' -SignerSubject $subject -StatusMessage $selfSignedMessage)
Assert-Blocks 'Unusable signature status' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'NotTrusted' -SignerSubject $subject -StatusMessage 'The signer certificate has been revoked.') 'unusable'
Assert-Passes 'Valid signature with matching subject' @(Get-SignerPinFailures -PinnedSubject $subject -Status 'Valid' -SignerSubject $subject)

# --- Regression guard on the shipped workflow text ----------------------------------------------
# The decision lives in the workflow steps as well as in the scripts, so a re-introduced
# 'exit 0' on the missing-secrets path must fail CI instead of a release run.
$workflowPath = [IO.Path]::Combine($PSScriptRoot, '..', 'workflows', 'release-desktop.yml')
$workflow = Get-Content -Raw -LiteralPath $workflowPath
if ($workflow -match 'exit\s+0') {
    throw 'release-desktop.yml contains a bare "exit 0" again; a tag build must fail closed when the signing secrets are missing (issue 588).'
}
foreach ($script in @('Assert-ReleaseSigningSecrets.ps1', 'Assert-ReleaseSignerPinned.ps1')) {
    if ($workflow -notlike "*$script*") { throw "release-desktop.yml no longer calls $script." }
}

# Both scripts must fail closed when they cannot tell which ref they are on.
foreach ($script in @('Assert-ReleaseSigningSecrets.ps1', 'Assert-ReleaseSignerPinned.ps1')) {
    $text = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot $script)
    if ($text -notmatch 'throw') { throw "$script has no fail-closed throw." }
}

# --- Rule 3: the release publisher runs where no signing secret is mapped ------------------------
# Issue 591 part 2. 'Create GitHub Release' used to be a step of the build job, so the job holding
# the CODE_SIGNING / WINDOWS_SIGNING_* secrets and contents: write also spent that token on the
# public release API. Splitting the publisher into its own job shrinks what one leaked workflow token
# or one compromised action can reach.

# Text of one job of a workflow, located by its 2-space-indented key under 'jobs:'.
function Get-JobText {
    param([string[]]$Lines, [string]$JobName)
    $start = -1
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        if ($Lines[$i] -match "^\s{2}$([regex]::Escape($JobName)):\s*$") { $start = $i; break }
    }
    if ($start -lt 0) { return $null }
    $text = [System.Collections.Generic.List[string]]::new()
    for ($i = $start + 1; $i -lt $Lines.Count; $i++) {
        if ($Lines[$i] -match '^(\s{2}\S|\S)') { break }
        $text.Add($Lines[$i])
    }
    return ($text -join "`n")
}

function Get-JobStepText {
    param([string]$JobText, [string]$StepName)

    $pattern = "(?ms)^[ \t]{6}- name:\s*$([regex]::Escape($StepName))[ \t]*\r?\n(?<step>.*?)(?=^[ \t]{6}- name:|\z)"
    $match = [regex]::Match($JobText, $pattern)
    if (-not $match.Success) { return $null }
    return $match.Groups['step'].Value
}

# Every job key of a workflow, so a publisher hidden in a renamed job cannot escape the rule.
function Get-JobNames {
    param([string[]]$Lines)
    return @($Lines | ForEach-Object { if ($_ -match '^\s{2}([\w-]+):\s*$') { $Matches[1] } })
}

function Get-JobPermissionEntries {
    param([string]$JobText)

    $entries = [System.Collections.Generic.List[string]]::new()
    $inPermissions = $false
    foreach ($line in ($JobText -split '\r?\n')) {
        if ($line -match '^\s{4}permissions:\s*$') { $inPermissions = $true; continue }
        if (-not $inPermissions) { continue }
        if ($line -match '^\s{6}([a-z-]+):\s*([a-z]+)\s*$') {
            $entries.Add("$($Matches[1]):$($Matches[2])")
            continue
        }
        if ($line -match '^\s{4}\S') { break }
    }
    return $entries.ToArray()
}

function Assert-JobPermissionSet {
    param([string]$Name, [string]$JobText, [string[]]$Expected)

    $actual = @(Get-JobPermissionEntries -JobText $JobText | Sort-Object)
    $expectedSorted = @($Expected | Sort-Object)
    if (($actual -join ',') -cne ($expectedSorted -join ',')) {
        throw "$Name permissions must be [$($expectedSorted -join ', ')], got [$($actual -join ', ')]."
    }
}

function Get-PublisherJobFailures {
    param([string[]]$Lines, [string]$PublisherAction = 'action-gh-release', [string]$SecretMarker = 'WINDOWS_SIGNING_')

    $failures = [System.Collections.Generic.List[string]]::new()
    $publishers = @(Get-JobNames -Lines $Lines | Where-Object {
        (Get-JobText -Lines $Lines -JobName $_) -like "*$PublisherAction*"
    })
    if ($publishers.Count -eq 0) {
        $failures.Add("No job runs $PublisherAction, so a tag build publishes no release.")
        return $failures
    }
    if ($publishers.Count -gt 1) {
        $failures.Add("$PublisherAction runs in $($publishers.Count) jobs ($($publishers -join ', ')); it must run in exactly one.")
        return $failures
    }

    $job = $publishers[0]
    $text = Get-JobText -Lines $Lines -JobName $job
    if ($text -like "*$SecretMarker*") {
        $failures.Add("Job '$job' publishes the release while mapping a $SecretMarker* secret; the signing " +
            'secrets and the release-writing token must not be in the same job (issue 591).')
    }
    # The publisher consumes the build job's workflow artifact, and the default token of a job with no
    # explicit permissions block cannot read another job's artifacts, so the grant must be spelled out.
    if ($text -notmatch '(?m)^\s+actions:\s*read') {
        $failures.Add("Job '$job' has no 'actions: read' permission, so it cannot download the build artifact.")
    }
    if ($text -notmatch '(?m)^\s+needs:') {
        $failures.Add("Job '$job' does not depend on the build job, so it could publish an unfinished run.")
    }
    if ($text -notmatch "startsWith\(github\.ref,\s*'refs/tags/v'\)") {
        $failures.Add("Job '$job' is not gated on a v* tag ref, so a branch push would create a release.")
    }
    return $failures
}

$publishFixtures = [ordered]@{
    'Publisher with the signing secret in the same job' = @(Get-PublisherJobFailures -Lines @(
        'jobs:', '  release:', '    needs: build', '    if: startsWith(github.ref, ''refs/tags/v'')',
        '    permissions:', '      contents: write', '      actions: read',
        '      run: dotnet build $env:WINDOWS_SIGNING_CERT_BASE64',
        '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6'
    ))
    'Publisher without actions read' = @(Get-PublisherJobFailures -Lines @(
        'jobs:', '  release:', '    needs: build', '    if: startsWith(github.ref, ''refs/tags/v'')',
        '    permissions:', '      contents: write',
        '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6'
    ))
    'Publisher without needs' = @(Get-PublisherJobFailures -Lines @(
        'jobs:', '  release:', '    if: startsWith(github.ref, ''refs/tags/v'')',
        '    permissions:', '      contents: write', '      actions: read',
        '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6'
    ))
    'Publisher without a tag gate' = @(Get-PublisherJobFailures -Lines @(
        'jobs:', '  release:', '    needs: build',
        '    permissions:', '      contents: write', '      actions: read',
        '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6'
    ))
    'No publisher at all' = @(Get-PublisherJobFailures -Lines @('jobs:', '  build:', '    runs-on: windows-latest'))
    'Publisher in two jobs' = @(Get-PublisherJobFailures -Lines @(
        'jobs:',
        '  release-a:', '    needs: build', '    if: startsWith(github.ref, ''refs/tags/v'')',
        '    permissions:', '      contents: write', '      actions: read',
        '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6',
        '  release-b:', '    needs: build', '    if: startsWith(github.ref, ''refs/tags/v'')',
        '    permissions:', '      contents: write', '      actions: read',
        '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6'
    ))
}
foreach ($case in $publishFixtures.GetEnumerator()) {
    Assert-Blocks $case.Name @($case.Value) ''
}

Assert-Passes 'Publisher in its own secretless job' @(Get-PublisherJobFailures -Lines @(
    'jobs:',
    '  build:', '    runs-on: windows-latest', '      run: dotnet build',
    '  release:', '    needs: build', '    if: startsWith(github.ref, ''refs/tags/v'')',
    '    permissions:', '      contents: write', '      actions: read',
    '      uses: softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5 # v3.0.6'
))

# --- Rule 5: SBOM and provenance permissions stay isolated from signing and publishing ----------
$workflowLines = @(Get-Content -LiteralPath $workflowPath)
$sbomText = Get-JobText -Lines $workflowLines -JobName 'generate-release-sbom'
if ($null -eq $sbomText) { throw 'release-desktop.yml has no generate-release-sbom job.' }
$attestText = Get-JobText -Lines $workflowLines -JobName 'attest-release'
if ($null -eq $attestText) { throw 'release-desktop.yml has no attest-release job.' }
$buildText = Get-JobText -Lines $workflowLines -JobName 'build-standalone'
if ($null -eq $buildText) { throw 'release-desktop.yml has no build-standalone job.' }
$publishText = Get-JobText -Lines $workflowLines -JobName 'publish-release'
if ($null -eq $publishText) { throw 'release-desktop.yml has no publish-release job.' }

Assert-JobPermissionSet 'SBOM generation job' $sbomText @('actions:read', 'contents:read')
Assert-JobPermissionSet 'Attestation job' $attestText @('actions:read', 'attestations:write', 'contents:read', 'id-token:write')
Assert-JobPermissionSet 'Release publisher' $publishText @('actions:read', 'contents:write')
if ((Get-JobPermissionEntries -JobText $buildText) | Where-Object { $_ -in @('id-token:write', 'attestations:write') }) {
    throw 'The signing build job must not receive id-token: write or attestations: write.'
}
$defaultPermissionsMatch = [regex]::Match($workflow, '(?m)^permissions:\s*\r?\n(?<permissions>(?:^  [^\r\n]*\r?\n?)+)')
if ($defaultPermissionsMatch.Groups['permissions'].Value -match '(?m)^\s+(?:id-token|attestations):\s*write\s*$') {
    throw 'Workflow-level permissions must not grant attestation write access to the signing build job.'
}
if ($sbomText -match 'WINDOWS_SIGNING_') { throw 'The SBOM generation job must not map a signing secret.' }
if ($attestText -match 'WINDOWS_SIGNING_') { throw 'The attestation job must not map a signing secret.' }
if ($attestText -match 'anchore/sbom-action') { throw 'The SBOM generator must not run in the attestation job with OIDC permissions.' }
if ($sbomText -match '(?m)^\s{6}(?:id-token|attestations):\s*write\s*$') { throw 'The SBOM generator must not receive attestation permissions.' }
if ($sbomText -notmatch '(?m)^\s{4}needs:\s*build-standalone\s*$') { throw 'The SBOM job must consume the completed build job.' }
if ($attestText -notmatch '(?m)^\s{4}needs:\s*generate-release-sbom\s*$') { throw 'The attestation job must consume the completed SBOM job.' }
if ($publishText -notmatch '(?m)^\s{4}needs:\s*attest-release\s*$') { throw 'The publisher must consume the attested artifact job.' }

if ($sbomText -notmatch 'anchore/sbom-action@[0-9a-f]{40}\s*#\s*v\d+\.\d+\.\d+') {
    throw 'The SBOM generator must be pinned to a full commit SHA with a version comment.'
}
if ($sbomText -notmatch '(?m)^\s+format:\s*cyclonedx-json\s*$' -or
    $sbomText -notmatch '(?m)^\s+syft-version:\s*v\d+\.\d+\.\d+\s*$' -or
    $sbomText -notmatch '(?m)^\s+output-file:\s*publish/asterly-sbom\.cdx\.json\s*$' -or
    $sbomText -notmatch '(?m)^\s+upload-artifact:\s*false\s*$' -or
    $sbomText -notmatch '(?m)^\s+upload-release-assets:\s*false\s*$') {
    throw 'The SBOM job must emit a pinned CycloneDX JSON file without uploading it directly.'
}
if ($attestText -notmatch 'actions/attest-build-provenance@[0-9a-f]{40}\s*#\s*v\d+\.\d+\.\d+') {
    throw 'Build provenance must use the GitHub attestation action pinned by full SHA and version.'
}
$subjectPathsMatch = [regex]::Match($attestText, '(?m)^[ \t]{10}subject-path:[ \t]*\|[ \t]*\r?\n(?<paths>(?:^[ \t]{12}[^\r\n]+\r?\n?)+)')
$subjectPaths = $subjectPathsMatch.Groups['paths'].Value
foreach ($subject in @('publish/Asterly-Setup.exe', 'publish/Asterly-win-x64.zip', 'publish/asterly-sbom.cdx.json')) {
    if ($subject -cnotin @($subjectPaths -split '\r?\n' | ForEach-Object { $_.Trim() })) {
        throw "The provenance attestation does not include '$subject'."
    }
}
if ($sbomText -notmatch 'actions/download-artifact@[0-9a-f]{40}') { throw 'The SBOM job must download build files through a pinned action.' }
if ($sbomText -notmatch 'actions/upload-artifact@[0-9a-f]{40}') { throw 'The SBOM job must upload its output through a pinned action.' }
if ($attestText -notmatch 'actions/download-artifact@[0-9a-f]{40}') { throw 'The attestation job must download the build artifact through a pinned action.' }
if ($attestText -notmatch 'actions/upload-artifact@[0-9a-f]{40}') { throw 'The attestation job must upload the final release artifact through a pinned action.' }
if ($sbomText -notmatch 'SHA256SUMS' -or $sbomText -notmatch 'asterly-sbom\.cdx\.json') {
    throw 'The final artifact and SHA256SUMS must include the CycloneDX SBOM.'
}
if ($publishText -notmatch 'asterly-sbom\.cdx\.json' -or $publishText -notmatch 'SHA256SUMS') {
    throw 'The release publisher must publish the SBOM and its SHA256SUMS entry.'
}

# --- Third-party notices are checked, packaged, checksummed and attested -------------------------
$noticeCheckStep = Get-JobStepText -JobText $buildText -StepName 'Check third-party notices'
if ($null -eq $noticeCheckStep -or $noticeCheckStep -notmatch 'Generate-ThirdPartyNotices\.ps1 -Check') {
    throw 'The build job must run Generate-ThirdPartyNotices.ps1 -Check after the standalone publish.'
}
if ($noticeCheckStep -notmatch 'THIRD-PARTY-NOTICES\.txt' -or
    $noticeCheckStep -notmatch 'Test-Path -LiteralPath \$noticesPath' -or
    $noticeCheckStep -notmatch '\$notices\.Length -eq 0') {
    throw 'The release must fail if the generated third-party notices file is missing or empty.'
}
$buildStandaloneIndex = $buildText.IndexOf('name: Build standalone Windows binary and single-file setup')
$noticeCheckIndex = $buildText.IndexOf('name: Check third-party notices')
if ($buildStandaloneIndex -lt 0 -or $noticeCheckIndex -le $buildStandaloneIndex) {
    throw 'The notices coverage check must run after the standalone self-contained publish.'
}
$noticeStageStep = Get-JobStepText -JobText $buildText -StepName 'Stage third-party notices'
if ($null -eq $noticeStageStep -or
    $noticeStageStep -notmatch 'publish\\THIRD-PARTY-NOTICES\.txt' -or
    $noticeStageStep -notmatch 'publish\\Asterly-win-x64\\THIRD-PARTY-NOTICES\.txt') {
    throw 'The checked notices file must be staged as a release asset and inside the Windows ZIP payload.'
}
$noticeStageIndex = $buildText.IndexOf('name: Stage third-party notices')
$archiveIndex = $buildText.IndexOf('name: Archive standalone package')
if ($noticeStageIndex -lt 0 -or $archiveIndex -le $noticeStageIndex) {
    throw 'The notices file must be staged in the ZIP payload before the archive is created.'
}
$buildArtifactStep = Get-JobStepText -JobText $buildText -StepName 'Upload workflow artifacts'
if ($null -eq $buildArtifactStep -or $buildArtifactStep -notmatch 'publish\\THIRD-PARTY-NOTICES\.txt') {
    throw 'The build artifact must carry the standalone third-party notices asset forward.'
}
$checksumStep = Get-JobStepText -JobText $sbomText -StepName 'Write release checksums'
if ($null -eq $checksumStep -or
    $checksumStep -notmatch '(?m)^[ \t]{10}\$names\s*=\s*@\([^)\r\n]*THIRD-PARTY-NOTICES\.txt') {
    throw 'SHA256SUMS must include THIRD-PARTY-NOTICES.txt in the checksummed file list.'
}
$sbomArtifactStep = Get-JobStepText -JobText $sbomText -StepName 'Upload SBOM release artifact'
if ($null -eq $sbomArtifactStep -or $sbomArtifactStep -notmatch 'publish\\THIRD-PARTY-NOTICES\.txt') {
    throw 'The SBOM artifact must carry the third-party notices asset to the attestation job.'
}
$attestedNoticePath = 'publish/THIRD-PARTY-NOTICES.txt'
if ($attestedNoticePath -cnotin @($subjectPaths -split '\r?\n' | ForEach-Object { $_.Trim() })) {
    throw 'The provenance attestation does not include THIRD-PARTY-NOTICES.txt.'
}
$attestedArtifactStep = Get-JobStepText -JobText $attestText -StepName 'Upload attested release files'
if ($null -eq $attestedArtifactStep -or $attestedArtifactStep -notmatch 'publish\\THIRD-PARTY-NOTICES\.txt') {
    throw 'The attested artifact must carry THIRD-PARTY-NOTICES.txt to the publisher.'
}
$publisherDownloadStep = Get-JobStepText -JobText $publishText -StepName 'Download built release files'
if ($null -eq $publisherDownloadStep -or
    $publisherDownloadStep -notmatch "'Asterly-Setup\.exe'.*'THIRD-PARTY-NOTICES\.txt'") {
    throw 'The publisher must fail if THIRD-PARTY-NOTICES.txt is missing or empty after download.'
}
$releaseAssetMatch = [regex]::Match($publishText, '(?m)^[ \t]{10}files:[ \t]*\|[ \t]*\r?\n(?<paths>(?:^[ \t]{12}[^\r\n]+\r?\n?)+)')
$releaseAssetPaths = $releaseAssetMatch.Groups['paths'].Value -split '\r?\n' | ForEach-Object { $_.Trim() }
if ('publish\THIRD-PARTY-NOTICES.txt' -cnotin $releaseAssetPaths) {
    throw 'GitHub Release assets must include THIRD-PARTY-NOTICES.txt.'
}

# --- Rule 6: Inno Setup must come from an exact, hash-verified installer ------------------------
$innoInstallerPath = Join-Path $PSScriptRoot 'Install-InnoSetup.ps1'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$innoRecordPath = Join-Path $repoRoot 'installer\inno-setup-integrity.json'
if (-not (Test-Path -LiteralPath $innoInstallerPath)) { throw 'Install-InnoSetup.ps1 is missing; the release must not install mutable Inno Setup.' }
if (-not (Test-Path -LiteralPath $innoRecordPath)) { throw 'installer/inno-setup-integrity.json is missing; Inno Setup has no pinned installer hash.' }

. $innoInstallerPath
$innoRecord = Get-Content -Raw -LiteralPath $innoRecordPath | ConvertFrom-Json
Assert-Passes 'Exact Inno versioned source and hash' @(Get-InnoSetupRecordFailures -Record $innoRecord)
Assert-Passes 'Matching Inno installer hash' @(Get-InnoSetupHashFailures -Record $innoRecord -ObservedHash $innoRecord.sha256)
Assert-Blocks 'Floating Inno version' @(Get-InnoSetupRecordFailures -Record ([pscustomobject]@{
    version = '6.7.*'
    url = $innoRecord.url
    sha256 = $innoRecord.sha256
})) 'exact'
Assert-Blocks 'Mutable Inno download URL' @(Get-InnoSetupRecordFailures -Record ([pscustomobject]@{
    version = $innoRecord.version
    url = 'https://github.com/jrsoftware/issrc/releases/latest/download/innosetup.exe'
    sha256 = $innoRecord.sha256
})) 'versioned official release URL'
Assert-Blocks 'Malformed Inno installer hash' @(Get-InnoSetupRecordFailures -Record ([pscustomobject]@{
    version = $innoRecord.version
    url = $innoRecord.url
    sha256 = 'not-a-hash'
})) '64 hexadecimal'
Assert-Blocks 'Unverified Inno installer bytes' @(Get-InnoSetupHashFailures -Record $innoRecord -ObservedHash ('b' * 64)) 'does not match'
Assert-Blocks 'Inno installer was not hashed' @(Get-InnoSetupHashFailures -Record $innoRecord -ObservedHash '') 'not produced'
$engineBanner = "Inno Setup 6 Command-Line Compiler`nCompiler engine version: Inno Setup $($innoRecord.version)`n"
if ((Get-InnoEngineVersion -CompilerOutput $engineBanner) -cne $innoRecord.version) { throw 'Get-InnoEngineVersion does not read the compiler engine banner.' }
if ($null -ne (Get-InnoEngineVersion -CompilerOutput "Inno Setup 6 Command-Line Compiler`nProductVersion 0.0.0.0")) { throw 'Get-InnoEngineVersion must return null when the banner has no engine version.' }

$workflow = Get-Content -Raw -LiteralPath $workflowPath
if ($workflow -notmatch 'Install-InnoSetup\.ps1') { throw 'release-desktop.yml does not install Inno Setup through the verified script.' }
if ($workflow -match '(?im)choco\s+install\s+innosetup') { throw 'release-desktop.yml still installs Inno Setup from mutable Chocolatey metadata.' }
# A plain scalar that starts with "&" is a YAML anchor, not a PowerShell call operator: GitHub rejects the whole file ("workflow file issue") and no tag run starts.
if ($workflow -match '(?m)^\s*(-\s+)?run:\s+&\s') { throw 'release-desktop.yml has a run: value starting with "& " (a YAML anchor); drop the call operator or quote the value.' }
$innoScriptText = (Get-Content -LiteralPath $innoInstallerPath | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
$downloadIndex = $innoScriptText.IndexOf('Invoke-WebRequest')
$hashIndex = $innoScriptText.IndexOf('Get-FileHash')
$verifyIndex = $innoScriptText.IndexOf('Get-InnoSetupHashFailures -Record $record -ObservedHash $actualHash')
$runInstallerIndex = $innoScriptText.IndexOf('Start-Process -FilePath $installerPath')
if ($downloadIndex -lt 0 -or $hashIndex -le $downloadIndex -or $verifyIndex -le $hashIndex -or $runInstallerIndex -le $verifyIndex) {
    throw 'Install-InnoSetup.ps1 must download, hash, compare with the pin, and only then run the installer.'
}

# The shipped workflow must obey rule 3, and the build job must keep verifying what it signs.
$workflowLines = @(Get-Content -LiteralPath $workflowPath)
foreach ($failure in @(Get-PublisherJobFailures -Lines $workflowLines)) { throw "release-desktop.yml: $failure" }
$buildText = Get-JobText -Lines $workflowLines -JobName 'build-standalone'
if ($null -eq $buildText) { throw 'release-desktop.yml has no build-standalone job.' }
if ($buildText -notlike '*upload-artifact*') { throw 'The build job no longer uploads its artifacts, so the publisher would have nothing to download.' }
if ($buildText -notlike '*Assert-ReleaseSignerPinned.ps1*') { throw 'The build job no longer asserts the release signer pin (issue 588).' }
if ($buildText -like '*action-gh-release*') { throw "'Create GitHub Release' is back inside the build job that holds the signing secrets (issue 591)." }

# upload-artifact stores multi-file uploads flat, so a download straight into '.' leaves publish/<name> missing (v1.17.48 failed that way): downloads go to a stage folder and are placed under publish by name.
if ($workflow -match '(?ms)download-artifact@[^\r\n]*\r?\n\s*with:\r?\n\s*name:[^\r\n]*\r?\n\s*path:\s*\.\s*\r?\n') { throw 'release-desktop.yml downloads an artifact straight into the workspace root; stage it and place the files under publish by name.' }
Write-Output 'Release signing tests passed: the publisher stays secretless; SBOM and provenance permissions stay isolated; and third-party notices are checked, checksummed, included in the ZIP and attested.'
