param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$Version = "",
    # Optional PFX used to Authenticode-sign Asterly.exe and the setup; its password is read from ASTERLY_SIGNING_CERT_PASSWORD (the old name MAFBOT_SIGNING_CERT_PASSWORD still works).
    [string]$SigningCertificatePath = ""
)

$ErrorActionPreference = "Stop"
# ASTERLY_SIGNING_CERT_PASSWORD wins; the pre-rename name still works (issue 433).
$SigningPassword = if ($env:ASTERLY_SIGNING_CERT_PASSWORD) { $env:ASTERLY_SIGNING_CERT_PASSWORD } else { $env:MAFBOT_SIGNING_CERT_PASSWORD }
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
if ([string]::IsNullOrWhiteSpace($Version)) {
    $versionNode = Select-Xml -Path (Join-Path $RepoRoot "Directory.Build.props") -XPath "/Project/PropertyGroup/Version" |
        Select-Object -First 1
    if (-not $versionNode) {
        throw "Release version is missing from Directory.Build.props."
    }
    $Version = $versionNode.Node.InnerText.Trim()
}
if ($Version -notmatch "^\d+\.\d+\.\d+$") {
    throw "Version must use the semantic version format X.Y.Z."
}
$WebDir = Join-Path $RepoRoot "src\asterly-web"
$DesktopDir = Join-Path $RepoRoot "src\Asterly.Desktop"
$DesktopWwwRoot = Join-Path $DesktopDir "wwwroot"
$PublishOut = Join-Path $RepoRoot "publish\Asterly-$Runtime"

function Invoke-CodeSigning([string]$FilePath) {
    if ([string]::IsNullOrWhiteSpace($SigningCertificatePath)) { return }
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (-not $signtool) { throw "signtool.exe was not found; install the Windows SDK to sign release builds." }
    Write-Host "==> Signing $FilePath..." -ForegroundColor Cyan
    & $signtool.FullName sign /fd sha256 /f $SigningCertificatePath /p $SigningPassword /tr http://timestamp.digicert.com /td sha256 $FilePath
    if ($LASTEXITCODE -ne 0) { throw "Signing $FilePath failed." }
    & $signtool.FullName verify /pa $FilePath
    if ($LASTEXITCODE -ne 0) {
        # A self-signed certificate is not chained to a trusted root on the build machine, so /pa fails even for a
        # correct signature. Accept exactly that case: the file hash is intact, the signer is the certificate we signed
        # with and the signature is timestamped. Anything else (hash mismatch, not signed) still fails the build.
        $signature = Get-AuthenticodeSignature -FilePath $FilePath
        $expectedSubject = ([System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile($SigningCertificatePath, $SigningPassword)).Subject
        $untrustedRootOnly = $signature.Status -ne 'HashMismatch' -and $signature.Status -ne 'NotSigned' -and
            $signature.StatusMessage -match 'root'
        if (-not ($untrustedRootOnly -and $signature.SignerCertificate -and $signature.SignerCertificate.Subject -eq $expectedSubject -and $signature.TimeStamperCertificate)) {
            throw "Signature verification of $FilePath failed ($($signature.Status): $($signature.StatusMessage))."
        }
        Write-Warning "$FilePath is signed by '$expectedSubject', which is not chained to a trusted root (self-signed certificate)."
        # The accepted signtool failure must not become the script's exit code.
        $global:LASTEXITCODE = 0
    }
}

Write-Host "==> 1. Building React frontend (pnpm)..." -ForegroundColor Cyan
pnpm --dir $WebDir install --frozen-lockfile
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
pnpm --dir $WebDir build
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> 2. Syncing frontend dist to Asterly.Desktop\wwwroot..." -ForegroundColor Cyan
if (Test-Path $DesktopWwwRoot) { Remove-Item $DesktopWwwRoot -Recurse -Force }
New-Item -ItemType Directory -Path $DesktopWwwRoot | Out-Null
Copy-Item -Path (Join-Path $WebDir "dist\*") -Destination $DesktopWwwRoot -Recurse -Force

Write-Host "==> 3. Publishing standalone single-file Asterly.exe ($Runtime)..." -ForegroundColor Cyan
if (Test-Path $PublishOut) { Remove-Item $PublishOut -Recurse -Force }
dotnet publish (Join-Path $DesktopDir "Asterly.Desktop.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:RestoreLockedMode=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$Version `
    -o $PublishOut
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> 3.1 Generating third-party notices..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "Generate-ThirdPartyNotices.ps1")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Invoke-CodeSigning (Join-Path $PublishOut "Asterly.exe")
Write-Host "==> Standalone build ready at: $PublishOut\Asterly.exe" -ForegroundColor Green

$iscc = Get-Command iscc -ErrorAction SilentlyContinue
if (-not $iscc) {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        "${env:LOCALAPPDATA}\Programs\Inno Setup 6\ISCC.exe"
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) {
            $iscc = Get-Command $candidate
            break
        }
    }
}

if ($iscc) {
    Write-Host "==> 4. Compiling Inno Setup installer (v$Version)..." -ForegroundColor Cyan
    & $iscc.Source "/DMyAppVersion=$Version" (Join-Path $PSScriptRoot "Asterly.iss")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Invoke-CodeSigning (Join-Path $RepoRoot "publish\Asterly-Setup.exe")
    # Issue 433: builds from before the rename look for this asset name. Same bytes, copied after signing, so the
    # signature and the SHA-256 are identical. Dropped after two releases (docs/decisions/0012).
    Copy-Item (Join-Path $RepoRoot "publish\Asterly-Setup.exe") (Join-Path $RepoRoot "publish\MAFBot-Setup.exe") -Force
    Write-Host "==> Installer ready in: $(Join-Path $RepoRoot 'publish')" -ForegroundColor Green
} else {
    Write-Host "==> Inno Setup (ISCC.exe) not found. Install Inno Setup 6 and run: iscc installer\Asterly.iss" -ForegroundColor Yellow
}
