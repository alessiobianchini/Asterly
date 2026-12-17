param(
    # Combine, not Join-Path with a backslash: '..\..' is one literal segment on Linux, where the
    # separator is '/', and the check would then resolve nothing and fail closed on ubuntu-latest.
    [string]$Root = [IO.Path]::Combine($PSScriptRoot, '..', '..')
)

# Supply-chain pin: every third-party action must be resolved by full commit SHA, never by a mutable
# tag. A re-tagged upstream release would otherwise run attacker code with the job's token, and the
# release job runs with 'contents: write' after having held the signing PFX.
# Local path refs ('./...') are in-repo and not affected.
$ErrorActionPreference = 'Stop'

$UsesPattern = '(?:^|\s)(?:-\s+)?uses:\s*(?<action>[^\s@]+)@(?<ref>[^\s#]+)(?<rest>.*)$'

function Get-ActionPinFailures {
    param(
        [string]$FilePath,
        [string[]]$Lines
    )

    $failures = [System.Collections.Generic.List[string]]::new()
    $lineNumber = 0
    foreach ($line in $Lines) {
        $lineNumber++
        $match = [regex]::Match($line, $UsesPattern)
        if (-not $match.Success) { continue }
        $action = $match.Groups['action'].Value
        if ($action.StartsWith('./')) { continue }
        $ref = $match.Groups['ref'].Value
        if ($ref -cnotmatch '^[0-9a-f]{40}$') {
            $failures.Add("${FilePath}:${lineNumber} '$action' uses the mutable ref '$ref' instead of a commit SHA.")
            continue
        }
        # A bare SHA is unreadable and leaves no record of the version Dependabot bumped from,
        # so every SHA pin keeps its original version in a trailing comment.
        if ($match.Groups['rest'].Value -cnotmatch '#\s*v?[0-9]+(\.[0-9]+)*') {
            $failures.Add("${FilePath}:${lineNumber} '$action' is SHA-pinned without its '# v...' version comment.")
        }
    }
    return $failures
}

function Get-WorkflowFiles {
    param([string]$RootPath)

    # Discover the two directories by path, never by matching a separator into FullName: the lint and
    # e2e jobs run on Linux, where the separator is '/', so a backslash pattern matched nothing and
    # the check failed closed with 'no workflow files found'.
    $found = @()
    foreach ($directory in @('workflows', 'actions')) {
        $candidate = [IO.Path]::Combine($RootPath, '.github', $directory)
        if (Test-Path -LiteralPath $candidate) {
            $found += @(Get-ChildItem -LiteralPath $candidate -Recurse -File |
                Where-Object { $_.Extension -eq '.yml' -or $_.Extension -eq '.yaml' })
        }
    }
    return $found
}

function Get-RepositoryRelativePath {
    param([string]$RootPath, [string]$FilePath)

    # Reported as a '/'-separated path on every runner: the lint and e2e jobs are Linux, where
    # FullName uses '/' and DirectorySeparatorChar is '/'.
    $separator = [IO.Path]::DirectorySeparatorChar
    return $FilePath.Substring($RootPath.Length).TrimStart($separator, '/').Replace($separator, '/')
}

if ($MyInvocation.InvocationName -ne '.') {
    $rootPath = [IO.Path]::GetFullPath((Join-Path $Root '.'))
    $files = @(Get-WorkflowFiles -RootPath $rootPath)
    if ($files.Count -eq 0) { throw 'No workflow files found to check; the check itself is broken.' }

    $failures = @()
    foreach ($file in $files) {
        $relative = Get-RepositoryRelativePath -RootPath $rootPath -FilePath $file.FullName
        $failures += @(Get-ActionPinFailures -FilePath $relative -Lines @(Get-Content -LiteralPath $file.FullName))
    }
    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host "::error::$_" }
        throw "$($failures.Count) third-party action reference(s) are not pinned to a commit SHA with a '# v...' comment."
    }
    Write-Host "Action pin check passed: $($files.Count) workflow files, every third-party action resolved by commit SHA."
}
