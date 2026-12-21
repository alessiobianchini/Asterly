$ErrorActionPreference = 'Stop'

function Get-InnoSetupRecordFailures {
    param([Parameter(Mandatory)][object]$Record)

    $failures = [System.Collections.Generic.List[string]]::new()
    if ($Record.version -notmatch '^\d+\.\d+\.\d+$') {
        $failures.Add('Inno Setup version must be an exact major.minor.patch value.')
    } else {
        $releaseTag = 'is-' + $Record.version.Replace('.', '_')
        $expectedUrl = "https://github.com/jrsoftware/issrc/releases/download/$releaseTag/innosetup-$($Record.version).exe"
        if ($Record.url -cne $expectedUrl) {
            $failures.Add('Inno Setup URL must be the exact versioned official release URL.')
        }
    }

    if ($Record.sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
        $failures.Add('Inno Setup SHA-256 must contain exactly 64 hexadecimal characters.')
    }

    return $failures.ToArray()
}

function Get-InnoSetupHashFailures {
    param(
        [Parameter(Mandatory)][object]$Record,
        [AllowEmptyString()][string]$ObservedHash
    )

    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($failure in @(Get-InnoSetupRecordFailures -Record $Record)) { $failures.Add($failure) }

    if ($ObservedHash -notmatch '^[A-Fa-f0-9]{64}$') {
        $failures.Add('Inno Setup installer SHA-256 was not produced.')
    } elseif ($Record.sha256 -match '^[A-Fa-f0-9]{64}$' -and $ObservedHash -ine $Record.sha256) {
        $failures.Add('Downloaded Inno Setup SHA-256 does not match the integrity record.')
    }

    return $failures.ToArray()
}

function Get-InnoEngineVersion {
    param([AllowEmptyString()][string]$CompilerOutput)

    if ($CompilerOutput -match '(?m)Compiler engine version:\s*Inno Setup\s+(\d+\.\d+\.\d+)') { return $Matches[1] }
    return $null
}

function Install-InnoSetup {
    $repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
    $recordPath = Join-Path $repoRoot 'installer\inno-setup-integrity.json'
    if (-not (Test-Path -LiteralPath $recordPath)) { throw "Inno Setup integrity record is missing: $recordPath" }

    $record = Get-Content -Raw -LiteralPath $recordPath | ConvertFrom-Json
    $recordFailures = @(Get-InnoSetupRecordFailures -Record $record)
    if ($recordFailures.Count -gt 0) { throw "Invalid Inno Setup integrity record: $($recordFailures -join '; ')" }

    $tempRoot = if (-not [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) { $env:RUNNER_TEMP } else { $env:TEMP }
    if ([string]::IsNullOrWhiteSpace($tempRoot)) { throw 'No temporary directory is available for the Inno Setup download.' }
    $downloadDirectory = Join-Path $tempRoot "asterly-inno-$($record.version)-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $downloadDirectory | Out-Null

    $installerPath = Join-Path $downloadDirectory "innosetup-$($record.version).exe"
    Invoke-WebRequest -Uri $record.url -OutFile $installerPath -UseBasicParsing
    $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $installerPath).Hash.ToLowerInvariant()
    $hashFailures = @(Get-InnoSetupHashFailures -Record $record -ObservedHash $actualHash)
    if ($hashFailures.Count -gt 0) { throw "Inno Setup installer failed integrity verification: $($hashFailures -join '; ')" }

    $installerProcess = Start-Process -FilePath $installerPath -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-') -Wait -PassThru
    if ($installerProcess.ExitCode -ne 0) { throw "Inno Setup installer exited with code $($installerProcess.ExitCode)." }

    $compilerPaths = @(
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    $compilerPath = $compilerPaths | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $compilerPath) { throw 'Inno Setup installer completed, but ISCC.exe was not found in a supported installation directory.' }

    # ISCC.exe carries no usable version resource (the runner reported 0.0.0.0 for 6.7.4), so ask the compiler: every
    # compile prints "Compiler engine version: Inno Setup X.Y.Z". The installer bytes are already pinned by SHA-256, so
    # an unparseable banner only warns, while a parsed version that differs from the pin stops the build.
    $probeDirectory = Join-Path $tempRoot "asterly-inno-probe-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $probeDirectory | Out-Null
    $probeScript = Join-Path $probeDirectory 'probe.iss'
    Set-Content -LiteralPath $probeScript -Encoding ascii -Value @('[Setup]', 'AppName=Probe', 'AppVersion=1', 'DefaultDirName={tmp}\probe', 'Output=no')
    $probeOutput = (& $compilerPath $probeScript 2>&1 | Out-String)
    $installedVersion = Get-InnoEngineVersion -CompilerOutput $probeOutput
    if ($null -eq $installedVersion) {
        Write-Warning 'Could not read the Inno Setup engine version from the compiler output; relying on the verified installer SHA-256.'
        $installedVersion = $record.version
    } elseif ($installedVersion -cne $record.version) {
        throw "Installed Inno Setup version '$installedVersion' does not match the pinned version '$($record.version)'."
    }

    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_PATH)) {
        $compilerDirectory = [IO.Path]::GetDirectoryName($compilerPath)
        [IO.File]::AppendAllText($env:GITHUB_PATH, "$compilerDirectory`n")
    }
    Write-Output "Installed Inno Setup $installedVersion; installer SHA-256 $actualHash."
}

if ($MyInvocation.InvocationName -ne '.') {
    Install-InnoSetup
}
