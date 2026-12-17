param(
    # Ref the run is on; GITHUB_REF provides it in CI.
    [string]$ReleaseRef = $env:GITHUB_REF,
    # The subject the updater pins into Asterly.exe (set by the "Prepare code signing" step).
    [string]$PinnedSubject = $env:ASTERLY_UPDATE_SIGNER_SUBJECT,
    [string[]]$FilePaths = @()
)

# Issue 588, second half: a release build must end up carrying the signer subject the updater will
# later demand. An empty pin means the binary trusts checksums only - the exact silent downgrade
# this issue is about - so on a tag run that is rejected instead of shipping quietly.
# The subject comparison and the Authenticode rules themselves are unchanged; this asserts the
# outcome of the existing signing step, it does not replace the updater's verification.
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'Assert-ReleaseSigningSecrets.ps1')

function Get-SignerPinFailures {
    param(
        [string]$PinnedSubject,
        [string]$Status,
        [string]$SignerSubject,
        [bool]$TimestampPresent = $true,
        [string]$StatusMessage = '',
        [string]$FilePath = ''
    )

    $failures = [System.Collections.Generic.List[string]]::new()
    $where = if ($FilePath) { " of $FilePath" } else { '' }

    if ([string]::IsNullOrWhiteSpace($PinnedSubject)) {
        $failures.Add("Release build$where has no pinned signer subject: the updater would accept any installer whose SHA-256 is listed. Set the signing secrets so the certificate subject is pinned.")
        return $failures
    }

    if ($Status -eq 'NotSigned' -or [string]::IsNullOrWhiteSpace($SignerSubject)) {
        $failures.Add("Release build$where is not signed: an Authenticode signature from '$PinnedSubject' is required.")
        return $failures
    }

    if ($Status -eq 'HashMismatch') {
        $failures.Add("Release build$where failed Authenticode hashing (HashMismatch); refusing to publish it.")
        return $failures
    }

    if ($SignerSubject -cne $PinnedSubject) {
        $failures.Add("Release build$where is signed by '$SignerSubject', not the pinned publisher '$PinnedSubject'.")
        return $failures
    }

    # A self-signed certificate is not chained to a trusted root on the build machine, which is the
    # documented setup (README "Release signing"); that is the only non-Valid status we accept, and
    # only when the message actually says so - the same shape build-standalone.ps1 tolerates today.
    if ($Status -ne 'Valid' -and -not ($StatusMessage -match 'root')) {
        $failures.Add("Release build$where has an unusable signature ($Status : $StatusMessage).")
    }

    # The RFC 3161 timestamp is what keeps a signature valid after the certificate expires.
    if (-not $TimestampPresent) {
        $failures.Add("Release build$where is signed without a timestamp, so it stops validating once the certificate expires.")
    }

    return $failures
}

if ($MyInvocation.InvocationName -ne '.') {
    if ([string]::IsNullOrWhiteSpace($ReleaseRef)) {
        throw 'Unable to tell which ref this run is on (GITHUB_REF is empty); refusing to publish an unverified release.'
    }
    if (-not (Get-IsReleaseTagRef -Ref $ReleaseRef)) {
        Write-Host "Skipping the pinned-signer assertion: $ReleaseRef is not a release tag."
        return
    }
    if ($FilePaths.Count -eq 0) {
        throw 'No artifact paths were given to assert; refusing to publish a release that was never checked.'
    }

    $failures = @()
    foreach ($path in $FilePaths) {
        if (-not (Test-Path -LiteralPath $path)) {
            $failures += "Expected release artifact '$path' does not exist."
            continue
        }
        $signature = Get-AuthenticodeSignature -FilePath $path
        $subject = if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { '' }
        $failures += @(Get-SignerPinFailures -PinnedSubject $PinnedSubject -Status $signature.Status.ToString() `
            -SignerSubject $subject -TimestampPresent ($null -ne $signature.TimeStamperCertificate) `
            -StatusMessage $signature.StatusMessage -FilePath $path)
    }

    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host "::error::$_" }
        throw "Release blocked: $($failures.Count) artifact signature check(s) failed on $ReleaseRef."
    }
    Write-Host "Release signer assertion passed: every artifact is signed by the pinned subject '$PinnedSubject'."
}
