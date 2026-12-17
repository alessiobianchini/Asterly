param(
    [string]$IntegrityPath = '',
    [string]$PackageRoot = '',
    [string]$ToolPath = '',
    [string]$AspireHome = '',
    [string]$RecordJson = ''
)

# Issue 707. The backend job used to run `dotnet tool install Aspire.Cli --version 17.0.0`, a
# version-only fetch: the action-pin guard only inspects `uses:` lines, so nothing in CI proved the
# CLI we executed was the CLI upstream published. This installs the same tool through a verified
# download: each package's SHA-256 must match .github/aspire-cli-integrity.json, `dotnet nuget
# verify --all` must be clean, and only then is the tool installed from those local files with
# `--source` (no network source), so an unverified package cannot slip in through the cache.
$ErrorActionPreference = 'Stop'

function Get-IntegrityFailures {
    param([pscustomobject]$Record, [hashtable]$Observed)

    $failures = [System.Collections.Generic.List[string]]::new()
    $version = "$($Record.version)"
    if ($version -notmatch '^\d+\.\d+\.\d+$') {
        $failures.Add("Aspire CLI integrity record has a non-exact version '$version'; pin an exact 'x.y.z' (no floating range).")
    }
    foreach ($package in @($Record.packages)) {
        $id = "$($package.id)"
        if ([string]::IsNullOrWhiteSpace($id)) {
            $failures.Add('Aspire CLI integrity record contains a package entry without an id.')
            continue
        }
        $expected = "$($package.sha256)".ToLowerInvariant()
        if ($expected -notmatch '^[0-9a-f]{64}$') {
            $failures.Add("Package '$id' has no usable SHA-256 in the integrity record (expected 64 hex characters, got '$($package.sha256)').")
            continue
        }
        if (-not $Observed.ContainsKey($id.ToLowerInvariant())) {
            $failures.Add("Package '$id' was never downloaded or hashed; refusing to install the Aspire CLI from an unverified source.")
            continue
        }
        $actual = "$($Observed[$id.ToLowerInvariant()])".ToLowerInvariant()
        if ($actual -ne $expected) {
            $failures.Add("Package '$id' $version hashed to $actual, not the pinned $expected. The download was altered or the pin is stale: update .github/aspire-cli-integrity.json deliberately, never silently.")
        }
    }
    return $failures
}

if ($MyInvocation.InvocationName -ne '.') {
    $repoRoot = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..'))
    if ([string]::IsNullOrWhiteSpace($IntegrityPath)) {
        $IntegrityPath = Join-Path $repoRoot '.github\aspire-cli-integrity.json'
    }
    if (-not (Test-Path -LiteralPath $IntegrityPath)) {
        throw "Integrity record '$IntegrityPath' is missing; refusing to install the Aspire CLI unpinned (issue 707)."
    }
    $record = if ($RecordJson) { $RecordJson | ConvertFrom-Json } else { Get-Content -Raw -LiteralPath $IntegrityPath | ConvertFrom-Json }

    if ([string]::IsNullOrWhiteSpace($PackageRoot)) { $PackageRoot = Join-Path $env:RUNNER_TEMP 'aspire-packages' }
    if ([string]::IsNullOrWhiteSpace($ToolPath)) { $ToolPath = Join-Path $env:RUNNER_TEMP 'aspire-cli' }
    if ([string]::IsNullOrWhiteSpace($AspireHome)) { $AspireHome = Join-Path $env:RUNNER_TEMP 'aspire-home' }
    New-Item -ItemType Directory -Force -Path $PackageRoot | Out-Null

    # 'aspire setup' validates the bundle layout against ASPIRE_HOME in its own process environment and
    # exits 6 if it is missing, so export it here - writing it to GITHUB_ENV afterwards is too late.
    $env:ASPIRE_HOME = $AspireHome

    $observed = @{}
    foreach ($package in @($record.packages)) {
        $id = "$($package.id)"
        $lower = $id.ToLowerInvariant()
        $nupkg = Join-Path $PackageRoot "$lower.$($record.version).nupkg"
        $url = "$($record.source.TrimEnd('/'))/$lower/$($record.version)/$lower.$($record.version).nupkg"
        Write-Host "Downloading $id $($record.version) for verification..."
        Invoke-WebRequest -Uri $url -OutFile $nupkg -UseBasicParsing
        $observed[$lower] = (Get-FileHash $nupkg -Algorithm SHA256).Hash.ToLowerInvariant()

        # Content hash + publisher signature. Fail closed: an unsigned or tampered package must stop
        # the job instead of being executed by the backend tests.
        & dotnet nuget verify $nupkg --all --force-english-output
        if ($LASTEXITCODE -ne 0) {
            throw "NuGet signature verification failed for $id $($record.version) (exit $LASTEXITCODE); see .github/aspire-cli-integrity.json."
        }
    }

    $failures = @(Get-IntegrityFailures -Record $record -Observed $observed)
    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host "::error::$_" }
        throw "Aspire CLI integrity check failed ($($failures.Count) problem(s))."
    }

    # Both pinned packages are present and verified, so installing with --source never touches the network.
    & dotnet tool install $record.packageId --version $record.version --tool-path $ToolPath --source $PackageRoot --no-cache
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool install of $record.packageId failed with exit $LASTEXITCODE." }

    & (Join-Path $ToolPath 'aspire.cmd') setup --install-path $AspireHome
    if ($LASTEXITCODE -ne 0) { throw "aspire setup failed with exit $LASTEXITCODE." }

    # Already exported for this step above; also persist it so the later aspire steps see the same value.
    # Outside CI GITHUB_ENV does not exist, so say so instead of writing to an empty-resolved path.
    if ([string]::IsNullOrWhiteSpace($env:GITHUB_ENV)) {
        Write-Warning "GITHUB_ENV is not set (not a GitHub Actions run); ASPIRE_HOME is '$AspireHome' - export it yourself before running 'aspire'."
    } else {
        "ASPIRE_HOME=$AspireHome" >> $env:GITHUB_ENV
    }
    Write-Host "Aspire CLI $($record.version) installed from verified packages (author cert $($record.authorCertSha256))."
}
