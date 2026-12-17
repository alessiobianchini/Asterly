param(
    # Ref the run is on. The runner provides GITHUB_REF to every step of every workflow.
    [string]$ReleaseRef = $env:GITHUB_REF,
    [string]$CertBase64 = $env:SIGNING_CERT_BASE64,
    [string]$CertPassword = $env:SIGNING_CERT_PASSWORD
)

# Issue 588. A v* tag run used to log an "Unsigned release" warning and 'exit 0' when the signing
# secrets were absent, so the tag pipeline published binaries that installed clients then trusted
# with only a SHA-256 to check them against - and that checksum was published by the same run.
# Rule: an unsigned build is legitimate only for a human-triggered workflow_dispatch run.
$ErrorActionPreference = 'Stop'

function Get-IsReleaseTagRef {
    param([string]$Ref)
    # Any refs/tags/v* counts as a release attempt, including a malformed or pre-release tag: the
    # existing vX.Y.Z format check still rejects those, and treating them as releases keeps this
    # rule fail-closed rather than quietly skipping the signature requirement.
    if ([string]::IsNullOrWhiteSpace($Ref)) { return $true }
    return $Ref.StartsWith('refs/tags/v')
}

function Get-SigningSecretsFailures {
    param([string]$Ref)

    $failures = [System.Collections.Generic.List[string]]::new()
    if (-not (Get-IsReleaseTagRef -Ref $Ref)) { return $failures }

    # Only reached when a signing secret is missing, so a release tag here is always a failure.
    $failures.Add('Release tags must sign their binaries: WINDOWS_SIGNING_CERT_BASE64 and ' +
        'WINDOWS_SIGNING_CERT_PASSWORD are both required on a v* tag run and at least one is ' +
        'missing or empty. Add the repository secrets, or run this workflow manually ' +
        '(workflow_dispatch) for an unsigned build. See README "Release signing".')
    return $failures
}

function Get-MissingSigningSecrets {
    param([string]$Base64, [string]$Password)
    $missing = [System.Collections.Generic.List[string]]::new()
    if ([string]::IsNullOrWhiteSpace($Base64)) { $missing.Add('WINDOWS_SIGNING_CERT_BASE64') }
    if ([string]::IsNullOrWhiteSpace($Password)) { $missing.Add('WINDOWS_SIGNING_CERT_PASSWORD') }
    return $missing
}

if ($MyInvocation.InvocationName -ne '.') {
    if ([string]::IsNullOrWhiteSpace($ReleaseRef)) {
        throw 'Unable to tell which ref this run is on (GITHUB_REF is empty); refusing to build a release unsigned.'
    }

    $missing = @(Get-MissingSigningSecrets -Base64 $CertBase64 -Password $CertPassword)
    if ($missing.Count -eq 0) {
        throw 'The signing-secrets guard ran with both secrets present; the workflow step that calls it is wrong.'
    }

    if (Get-IsReleaseTagRef -Ref $ReleaseRef) {
        $failures = @(Get-SigningSecretsFailures -Ref $ReleaseRef)
        $failures | ForEach-Object { Write-Host "::error::$_" }
        throw "Release blocked: $ReleaseRef is a release tag but $($missing -join ' and ') is not set, so its binaries would ship unsigned."
    }

    Write-Host "::warning title=Unsigned test build::$($missing -join ' and ') is not set, so this workflow_dispatch build is not Authenticode-signed and must not be published."
}
