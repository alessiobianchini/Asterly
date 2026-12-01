param(
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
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
$WebDir = Join-Path $RepoRoot "src\mafbot-web"
$DesktopDir = Join-Path $RepoRoot "src\MAFBot.Desktop"
$DesktopWwwRoot = Join-Path $DesktopDir "wwwroot"
$PublishOut = Join-Path $RepoRoot "publish\MAFBot-$Runtime"

Write-Host "==> 1. Building React frontend (pnpm)..." -ForegroundColor Cyan
pnpm --dir $WebDir install --frozen-lockfile
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
pnpm --dir $WebDir build
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> 2. Syncing frontend dist to MAFBot.Desktop\wwwroot..." -ForegroundColor Cyan
if (Test-Path $DesktopWwwRoot) { Remove-Item $DesktopWwwRoot -Recurse -Force }
New-Item -ItemType Directory -Path $DesktopWwwRoot | Out-Null
Copy-Item -Path (Join-Path $WebDir "dist\*") -Destination $DesktopWwwRoot -Recurse -Force

Write-Host "==> 3. Publishing standalone single-file MAFBot.exe ($Runtime)..." -ForegroundColor Cyan
if (Test-Path $PublishOut) { Remove-Item $PublishOut -Recurse -Force }
dotnet publish (Join-Path $DesktopDir "MAFBot.Desktop.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$Version `
    -o $PublishOut
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> Standalone build ready at: $PublishOut\MAFBot.exe" -ForegroundColor Green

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
    & $iscc.Source "/DMyAppVersion=$Version" (Join-Path $PSScriptRoot "MAFBot.iss")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "==> Installer ready in: $(Join-Path $RepoRoot 'publish')" -ForegroundColor Green
} else {
    Write-Host "==> Inno Setup (ISCC.exe) not found. Install Inno Setup 6 and run: iscc installer\MAFBot.iss" -ForegroundColor Yellow
}
