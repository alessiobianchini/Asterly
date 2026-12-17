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

Write-Output 'Release signing tests passed: a v* tag build without signing secrets or without a pinned signer blocks, a manual dispatch build stays allowed unsigned.'
