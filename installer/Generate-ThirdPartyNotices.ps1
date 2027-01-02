[CmdletBinding()]
param(
    [switch]$Check,
    [string]$OutputPath
)

$ErrorActionPreference = "Stop"
# Windows PowerShell 5.1 otherwise reads files without a BOM as ANSI and garbles accented names.
$PSDefaultParameterValues = @{ "Get-Content:Encoding" = "UTF8" }
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$OutputPath = if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    Join-Path $RepoRoot "THIRD-PARTY-NOTICES.txt"
} else {
    [System.IO.Path]::GetFullPath($OutputPath)
}

$ProductProjects = @(
    (Join-Path $RepoRoot "src\Asterly.Desktop\Asterly.Desktop.csproj"),
    (Join-Path $RepoRoot "src\Asterly.Api\Asterly.Api.csproj"),
    (Join-Path $RepoRoot "src\Asterly.ServiceDefaults\Asterly.ServiceDefaults.csproj")
)
$AllowedLicenses = @(
    "MIT", "MIT-0", "BSD-2-Clause", "BSD-3-Clause", "ISC", "Apache-2.0", "0BSD",
    "Unlicense", "CC0-1.0", "Zlib", "BSL-1.0", "BlueOak-1.0.0", "Python-2.0"
)

function Invoke-DotnetPackageList([string]$ProjectPath) {
    $result = & dotnet list $ProjectPath package --include-transitive --format json 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet list package failed for '$ProjectPath'."
    }

    return ($result -join [Environment]::NewLine) | ConvertFrom-Json
}

function Get-LicenseDecision([string]$Expression) {
    $value = if ($null -eq $Expression) { "" } else { $Expression.Trim() }
    if ([string]::IsNullOrWhiteSpace($value) -or $value -match "^(NOASSERTION|UNLICENSED)$|^SEE LICENSE IN\b|^https?://") {
        return [PSCustomObject]@{
            Display = if ([string]::IsNullOrWhiteSpace($value)) { "No license expression" } else { $value }
            LicenseIds = @()
            ReviewReason = "No usable SPDX license expression was provided."
        }
    }

    if ($value -match "\bWITH\b") {
        return [PSCustomObject]@{
            Display = $value
            LicenseIds = @()
            ReviewReason = "SPDX WITH expressions need a separate exception review."
        }
    }

    $operators = @()
    if ($value -match "\bAND\b") { $operators += "AND" }
    if ($value -match "\bOR\b") { $operators += "OR" }
    if ($operators.Count -gt 1) {
        return [PSCustomObject]@{
            Display = $value
            LicenseIds = @()
            ReviewReason = "Mixed AND/OR expression needs review."
        }
    }

    $parts = @($value -replace "[()]", "" -split "\s+(?:AND|OR)\s+" | ForEach-Object { $_.Trim() })
    $unknown = @($parts | Where-Object { $_ -notin $AllowedLicenses })
    if ($operators -contains "OR") {
        $selected = $parts | Where-Object { $_ -in $AllowedLicenses } | Select-Object -First 1
        if ($selected) {
            return [PSCustomObject]@{
                Display = "$value (selected $selected)"
                LicenseIds = @($selected)
                ReviewReason = $null
            }
        }
        return [PSCustomObject]@{
            Display = $value
            LicenseIds = @()
            ReviewReason = "No OR option is on the approved allowlist."
        }
    }

    if ($unknown.Count -gt 0) {
        $reason = if ($unknown -contains "CC-BY-4.0") {
            "CC-BY-4.0 is approved only for non-code assets."
        } elseif ($unknown -contains "OFL-1.1") {
            "OFL-1.1 is approved only for bundled fonts."
        } else {
            "One or more license identifiers are not on the approved allowlist."
        }
        return [PSCustomObject]@{
            Display = $value
            LicenseIds = @()
            ReviewReason = $reason
        }
    }

    return [PSCustomObject]@{
        Display = $value
        LicenseIds = $parts
        ReviewReason = $null
    }
}

function Get-PackageLicenseFiles([string]$PackagePath, [string]$DeclaredFile) {
    $files = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
    if (-not [string]::IsNullOrWhiteSpace($DeclaredFile)) {
        $declaredPath = Join-Path $PackagePath ($DeclaredFile -replace "/", "\")
        if (Test-Path -LiteralPath $declaredPath -PathType Leaf) {
            $files.Add((Get-Item -LiteralPath $declaredPath))
        }
    }

    if (Test-Path -LiteralPath $PackagePath -PathType Container) {
        Get-ChildItem -LiteralPath $PackagePath -File -Recurse |
            Where-Object { $_.Name -match "^(LICENSE|LICENCE|COPYING|NOTICE)(\.|$)" } |
            ForEach-Object {
                $knownPaths = @($files | ForEach-Object FullName)
                if ($_.FullName -notin $knownPaths) {
                    $files.Add($_)
                }
            }
    }

    return @($files | Sort-Object FullName -Unique)
}

function Get-CopyrightNotice([string]$MetadataNotice, [string[]]$LicenseTexts, [string]$Fallback) {
    if (-not [string]::IsNullOrWhiteSpace($MetadataNotice)) {
        return $MetadataNotice.Trim()
    }

    $notice = foreach ($text in $LicenseTexts) {
        [regex]::Matches($text, "(?m)^\s*(?:Copyright\b|©).{0,240}$") | ForEach-Object { $_.Value.Trim() }
    }
    $distinct = @($notice | Where-Object { $_ } | Sort-Object -Unique)
    if ($distinct.Count -gt 0) {
        return $distinct -join "; "
    }

    return $Fallback
}

function Add-ReviewItem([System.Collections.Generic.List[string]]$Items, [string]$Item) {
    if (-not $Items.Contains($Item)) {
        $Items.Add($Item)
    }
}

$NugetCacheOutput = & dotnet nuget locals global-packages --list 2>&1
if ($LASTEXITCODE -ne 0 -or ($NugetCacheOutput -join "") -notmatch "global-packages:\s*(.+)") {
    throw "Could not locate the NuGet global packages folder."
}
$NugetCache = $Matches[1].Trim()

$NugetPackages = @{}
$DirectNugetIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($projectPath in $ProductProjects) {
    if (-not (Test-Path -LiteralPath $projectPath)) {
        throw "Required product project '$projectPath' was not found."
    }

    $projectXml = [xml](Get-Content -LiteralPath $projectPath -Raw)
    foreach ($reference in $projectXml.SelectNodes("//PackageReference")) {
        $id = $reference.GetAttribute("Include")
        if ([string]::IsNullOrWhiteSpace($id)) {
            $id = $reference.GetAttribute("Update")
        }
        if (-not [string]::IsNullOrWhiteSpace($id)) {
            [void]$DirectNugetIds.Add($id)
        }
    }

    $packageList = Invoke-DotnetPackageList $projectPath
    foreach ($framework in $packageList.projects[0].frameworks) {
        foreach ($package in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
            if ($package.autoReferenced -eq "true") {
                continue
            }
            $key = "$($package.id.ToLowerInvariant())/$($package.resolvedVersion.ToLowerInvariant())"
            if (-not $NugetPackages.ContainsKey($key)) {
                $NugetPackages[$key] = [PSCustomObject]@{
                    Id = $package.id
                    Version = $package.resolvedVersion
                }
            }
        }
    }
}

$DirectNpmNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$WebDir = Join-Path $RepoRoot "src\asterly-web"
$PackageJson = Get-Content -LiteralPath (Join-Path $WebDir "package.json") -Raw | ConvertFrom-Json
foreach ($section in @($PackageJson.dependencies, $PackageJson.optionalDependencies)) {
    if ($section) {
        foreach ($property in $section.PSObject.Properties) {
            [void]$DirectNpmNames.Add($property.Name)
        }
    }
}

$PnpmOutput = & pnpm --dir $WebDir licenses list --prod --json 2>&1
if ($LASTEXITCODE -ne 0) {
    throw "pnpm licenses list --prod failed."
}
$PnpmLicenses = ($PnpmOutput -join [Environment]::NewLine) | ConvertFrom-Json

$Records = [System.Collections.Generic.List[object]]::new()
$ReviewItems = [System.Collections.Generic.List[string]]::new()
$LicenseTextSources = [System.Collections.Generic.List[object]]::new()
$MissingDirect = [System.Collections.Generic.List[string]]::new()

foreach ($package in ($NugetPackages.Values | Sort-Object Id, Version)) {
    $packagePath = Join-Path (Join-Path $NugetCache $package.Id.ToLowerInvariant()) $package.Version.ToLowerInvariant()
    $nuspec = Get-ChildItem -LiteralPath $packagePath -Filter "*.nuspec" -ErrorAction SilentlyContinue | Select-Object -First 1
    $licenseUrl = ""
    if (-not $nuspec) {
        $licenseExpression = ""
        $copyright = ""
        $declaredFile = ""
        Add-ReviewItem $ReviewItems "NuGet $($package.Id) $($package.Version): no .nuspec was found in the global package cache."
        $licenseDecision = Get-LicenseDecision ""
    } else {
        [xml]$nuspecXml = Get-Content -LiteralPath $nuspec.FullName -Raw
        $metadata = $nuspecXml.package.metadata
        $licenseExpression = [string]$metadata.license.InnerText
        $licenseUrl = [string]$metadata.licenseUrl
        $copyright = [string]$metadata.copyright
        $declaredFile = if ($metadata.license.type -eq "file") { $licenseExpression } else { "" }
        $licenseDecision = Get-LicenseDecision $licenseExpression
        if ([string]::IsNullOrWhiteSpace($licenseExpression) -and $licenseUrl) {
            Add-ReviewItem $ReviewItems "NuGet $($package.Id) $($package.Version): license URL only ($licenseUrl); no SPDX expression or retrievable package license text."
        }
    }

    $licenseFiles = @(Get-PackageLicenseFiles $packagePath $declaredFile)
    $licenseTexts = @($licenseFiles | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw })
    $copyright = Get-CopyrightNotice $copyright $licenseTexts "No explicit copyright notice was supplied."
    $direct = $DirectNugetIds.Contains($package.Id)

    foreach ($licenseId in $licenseDecision.LicenseIds) {
        foreach ($licenseFile in $licenseFiles) {
            $LicenseTextSources.Add([PSCustomObject]@{
                LicenseId = $licenseId
                Source = "NuGet $($package.Id) $($package.Version) ($($licenseFile.Name))"
                Text = Get-Content -LiteralPath $licenseFile.FullName -Raw
            })
        }
    }
    if ($licenseFiles.Count -gt 0 -and $licenseDecision.LicenseIds.Count -eq 0) {
        foreach ($licenseFile in $licenseFiles) {
            $LicenseTextSources.Add([PSCustomObject]@{
                LicenseId = "Other"
                Source = "NuGet $($package.Id) $($package.Version) ($($licenseFile.Name))"
                Text = Get-Content -LiteralPath $licenseFile.FullName -Raw
            })
        }
    }

    if ($licenseDecision.ReviewReason) {
        Add-ReviewItem $ReviewItems "NuGet $($package.Id) $($package.Version): $($licenseDecision.ReviewReason) Found: '$licenseExpression'."
    }

    $Records.Add([PSCustomObject]@{
        Source = "NuGet"
        Id = $package.Id
        Version = $package.Version
        Direct = $direct
        License = if ([string]::IsNullOrWhiteSpace($licenseExpression) -and $licenseUrl) { "License URL only: $licenseUrl" } elseif ([string]::IsNullOrWhiteSpace($licenseExpression)) { "No license expression" } else { $licenseDecision.Display }
        LicenseIds = $licenseDecision.LicenseIds
        Copyright = $copyright
        Files = $licenseFiles
        NativeAssets = @()
    })
}

foreach ($licenseGroupProperty in $PnpmLicenses.PSObject.Properties | Sort-Object Name) {
    $licenseGroup = $licenseGroupProperty.Name
    foreach ($npmPackage in $licenseGroupProperty.Value | Sort-Object name) {
        $versions = @($npmPackage.versions)
        $paths = @($npmPackage.paths)
        for ($index = 0; $index -lt $versions.Count; $index++) {
            $packagePath = if ($paths.Count -gt $index) { $paths[$index] } elseif ($paths.Count -gt 0) { $paths[0] } else { "" }
            if ($packagePath -and (Test-Path -LiteralPath $packagePath)) {
                $packagePath = (Resolve-Path -LiteralPath $packagePath).Path
            }
            $licenseFiles = if ($packagePath) { @(Get-PackageLicenseFiles $packagePath "") } else { @() }
            $licenseTexts = @($licenseFiles | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw })
            $licenseDecision = Get-LicenseDecision $licenseGroup
            $author = if ($npmPackage.author -is [string]) {
                $npmPackage.author
            } elseif ($npmPackage.author.name) {
                [string]$npmPackage.author.name
            } else {
                ""
            }
            $copyright = Get-CopyrightNotice "" $licenseTexts $(if ($author) { "No copyright line supplied; package author metadata: $author." } else { "No explicit copyright notice was supplied." })
            $direct = $DirectNpmNames.Contains([string]$npmPackage.name)
            foreach ($licenseId in $licenseDecision.LicenseIds) {
                foreach ($licenseFile in $licenseFiles) {
                    $LicenseTextSources.Add([PSCustomObject]@{
                        LicenseId = $licenseId
                        Source = "npm $($npmPackage.name) $($versions[$index]) ($($licenseFile.Name))"
                        Text = Get-Content -LiteralPath $licenseFile.FullName -Raw
                    })
                }
            }
            if ($licenseDecision.ReviewReason) {
                Add-ReviewItem $ReviewItems "npm $($npmPackage.name) $($versions[$index]): $($licenseDecision.ReviewReason) Found: '$licenseGroup'."
            }

            $Records.Add([PSCustomObject]@{
                Source = "npm"
                Id = [string]$npmPackage.name
                Version = [string]$versions[$index]
                Direct = $direct
                License = $licenseDecision.Display
                LicenseIds = $licenseDecision.LicenseIds
                Copyright = $copyright
                Files = $licenseFiles
                NativeAssets = @()
            })
        }
    }
}

foreach ($id in $DirectNugetIds) {
    if (-not ($Records | Where-Object { $_.Source -eq "NuGet" -and $_.Id -eq $id })) {
        $MissingDirect.Add("NuGet $id")
    }
}
foreach ($name in $DirectNpmNames) {
    if (-not ($Records | Where-Object { $_.Source -eq "npm" -and $_.Id -eq $name })) {
        $MissingDirect.Add("npm $name")
    }
}

$AssetsPath = Join-Path $RepoRoot "src\Asterly.Desktop\obj\project.assets.json"
if (Test-Path -LiteralPath $AssetsPath) {
    $assets = Get-Content -LiteralPath $AssetsPath -Raw | ConvertFrom-Json
    foreach ($targetName in $assets.targets.PSObject.Properties.Name | Where-Object { $_ -match "/win-x64$" }) {
        foreach ($targetPackage in $assets.targets.$targetName.PSObject.Properties) {
            $nativeAssetPaths = @()
            if ($targetPackage.Value.native) {
                $nativeAssetPaths += $targetPackage.Value.native.PSObject.Properties.Name
            }
            if ($targetPackage.Value.runtimeTargets) {
                $nativeAssetPaths += $targetPackage.Value.runtimeTargets.PSObject.Properties.Name
            }
            foreach ($assetPath in $nativeAssetPaths) {
                if ($assetPath -match "^runtimes/win-x64/native/") {
                    $packageId, $packageVersion = $targetPackage.Name -split "/", 2
                    $record = $Records | Where-Object { $_.Source -eq "NuGet" -and $_.Id -eq $packageId -and $_.Version -eq $packageVersion } | Select-Object -First 1
                    if ($record) {
                        $record.NativeAssets += $assetPath
                    }
                }
            }
        }
    }
}

$dotnetVersion = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0) {
    throw "Could not read the pinned .NET SDK version."
}
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source
$dotnetRoot = Split-Path -Parent $dotnetPath
$desktopProject = [xml](Get-Content -LiteralPath (Join-Path $RepoRoot "src\Asterly.Desktop\Asterly.Desktop.csproj") -Raw)
$frameworkText = [string]$desktopProject.Project.PropertyGroup.TargetFramework | Select-Object -First 1
$framework = $frameworkText -replace "-.*$", ""
$bundledVersionsPath = Join-Path $dotnetRoot "sdk\$dotnetVersion\Microsoft.NETCoreSdk.BundledVersions.props"
if (-not (Test-Path -LiteralPath $bundledVersionsPath)) {
    throw "Could not find SDK runtime pack metadata at '$bundledVersionsPath'."
}
$bundledVersions = [xml](Get-Content -LiteralPath $bundledVersionsPath -Raw)
$runtimeReference = $bundledVersions.SelectSingleNode("//KnownFrameworkReference[@Include='Microsoft.NETCore.App' and @TargetFramework='$framework']")
if (-not $runtimeReference) {
    throw "Could not find the .NET runtime pack version for '$framework'."
}
$runtimeVersion = $runtimeReference.GetAttribute("TargetingPackVersion")
$runtimePackageName = "microsoft.netcore.app.runtime.win-x64"
$runtimePackagePath = Join-Path (Join-Path $NugetCache $runtimePackageName) $runtimeVersion
$runtimeLicensePath = Join-Path $runtimePackagePath "LICENSE.TXT"
$runtimeNoticesPath = Join-Path $runtimePackagePath "THIRD-PARTY-NOTICES.TXT"
if (-not (Test-Path -LiteralPath $runtimeLicensePath) -or -not (Test-Path -LiteralPath $runtimeNoticesPath)) {
    throw "The .NET runtime $runtimeVersion license files were not found in the NuGet global package cache."
}
$runtimeLicenseText = Get-Content -LiteralPath $runtimeLicensePath -Raw
$runtimeNoticesText = Get-Content -LiteralPath $runtimeNoticesPath -Raw
$LicenseTextSources.Add([PSCustomObject]@{
    LicenseId = "MIT"
    Source = ".NET Runtime $runtimeVersion (LICENSE.TXT)"
    Text = $runtimeLicenseText
})
Add-ReviewItem $ReviewItems ".NET Runtime win-x64 ${runtimeVersion}: the bundled THIRD-PARTY-NOTICES.TXT includes component-specific terms that are not individually mapped to the approved SPDX allowlist (including Unicode data and ICU). Review the full runtime notice appendix."

$Builder = [System.Text.StringBuilder]::new()
[void]$Builder.AppendLine("THIRD-PARTY NOTICES")
[void]$Builder.AppendLine("===================")
[void]$Builder.AppendLine()
[void]$Builder.AppendLine("Generated by installer/Generate-ThirdPartyNotices.ps1. Do not edit this file by hand.")
[void]$Builder.AppendLine("Product dependencies are taken from the Desktop, API and ServiceDefaults project graphs and pnpm production dependencies.")
[void]$Builder.AppendLine()
[void]$Builder.AppendLine("BUNDLED NUGET DEPENDENCIES")
[void]$Builder.AppendLine("-------------------------")
foreach ($record in $Records | Where-Object Source -eq "NuGet" | Sort-Object Id, Version) {
    $kind = if ($record.Direct) { "direct" } else { "transitive" }
    [void]$Builder.AppendLine("Dependency: NuGet $($record.Id)@$($record.Version) ($kind)")
    [void]$Builder.AppendLine("  License: $($record.License)")
    [void]$Builder.AppendLine("  Copyright: $($record.Copyright)")
    if ($record.NativeAssets.Count -gt 0) {
        [void]$Builder.AppendLine("  Native payload: $($record.NativeAssets -join ', ')")
    }
}
[void]$Builder.AppendLine()
[void]$Builder.AppendLine("NPM PRODUCTION DEPENDENCIES")
[void]$Builder.AppendLine("---------------------------")
foreach ($record in $Records | Where-Object Source -eq "npm" | Sort-Object Id, Version) {
    $kind = if ($record.Direct) { "direct" } else { "transitive" }
    [void]$Builder.AppendLine("Dependency: npm $($record.Id)@$($record.Version) ($kind)")
    [void]$Builder.AppendLine("  License: $($record.License)")
    [void]$Builder.AppendLine("  Copyright: $($record.Copyright)")
}
[void]$Builder.AppendLine()
[void]$Builder.AppendLine("SELF-CONTAINED .NET RUNTIME")
[void]$Builder.AppendLine("---------------------------")
[void]$Builder.AppendLine("Runtime: Microsoft.NETCore.App.Runtime.win-x64 $runtimeVersion (from pinned SDK $dotnetVersion)")
[void]$Builder.AppendLine("Native NuGet assets for win-x64 are listed with their package above.")
[void]$Builder.AppendLine()
[void]$Builder.AppendLine("LICENSE TEXTS")
[void]$Builder.AppendLine("-------------")
foreach ($licenseId in $LicenseTextSources.LicenseId | Sort-Object -Unique) {
    if ($licenseId -eq "Other") {
        continue
    }
    $source = $LicenseTextSources | Where-Object LicenseId -eq $licenseId | Sort-Object Source | Select-Object -First 1
    if ($source) {
        [void]$Builder.AppendLine()
        [void]$Builder.AppendLine("SPDX $licenseId (text from $($source.Source))")
        [void]$Builder.AppendLine(("=" * 72))
        [void]$Builder.AppendLine($source.Text.TrimEnd())
    } else {
        Add-ReviewItem $ReviewItems "SPDX ${licenseId}: no local license text was found in the installed package graph."
    }
}
foreach ($record in $Records | Where-Object { $_.LicenseIds.Count -eq 0 -and $_.Files.Count -gt 0 } | Sort-Object Source, Id, Version) {
    foreach ($licenseFile in $record.Files) {
        [void]$Builder.AppendLine()
        [void]$Builder.AppendLine("$($record.Source) $($record.Id)@$($record.Version) - $($licenseFile.Name)")
        [void]$Builder.AppendLine(("=" * 72))
        [void]$Builder.AppendLine((Get-Content -LiteralPath $licenseFile.FullName -Raw).TrimEnd())
    }
}
[void]$Builder.AppendLine()
[void]$Builder.AppendLine(".NET RUNTIME LICENSE.TXT")
[void]$Builder.AppendLine("------------------------")
[void]$Builder.AppendLine($runtimeLicenseText.TrimEnd())
[void]$Builder.AppendLine()
[void]$Builder.AppendLine(".NET RUNTIME THIRD-PARTY-NOTICES.TXT")
[void]$Builder.AppendLine("------------------------------------")
[void]$Builder.AppendLine($runtimeNoticesText.TrimEnd())
[void]$Builder.AppendLine()
[void]$Builder.AppendLine("NEEDS REVIEW")
[void]$Builder.AppendLine("------------")
if ($ReviewItems.Count -eq 0) {
    [void]$Builder.AppendLine("None.")
} else {
    foreach ($item in $ReviewItems | Sort-Object -Unique) {
        [void]$Builder.AppendLine("- $item")
    }
}

$GeneratedText = $Builder.ToString()
if ($MissingDirect.Count -gt 0) {
    $missingText = $MissingDirect | Sort-Object -Unique
    if ($Check) {
        Write-Error "Direct dependency inventory is incomplete: $($missingText -join ', ')"
        exit 1
    }
    $GeneratedText += "`r`nMISSING DIRECT DEPENDENCIES`r`n---------------------------`r`n" + (($missingText | ForEach-Object { "- $_" }) -join "`r`n")
}

if ($Check) {
    if (-not (Test-Path -LiteralPath $OutputPath)) {
        Write-Error "Generated notice file '$OutputPath' is missing."
        exit 1
    }

    $existingText = Get-Content -LiteralPath $OutputPath -Raw
    $missingMarkers = [System.Collections.Generic.List[string]]::new()
    foreach ($record in $Records | Where-Object Direct) {
        $marker = "Dependency: $($record.Source) $($record.Id)@$($record.Version) (direct)"
        if (-not $existingText.Contains($marker)) {
            $missingMarkers.Add($marker)
        }
    }
    if ($MissingDirect.Count -gt 0 -or $missingMarkers.Count -gt 0) {
        $allMissing = @($MissingDirect) + @($missingMarkers)
        Write-Error "Direct dependencies are missing from the notice file: $($allMissing -join '; ')"
        exit 1
    }

    $nugetDirectCount = @($Records | Where-Object { $_.Source -eq "NuGet" -and $_.Direct }).Count
    $npmDirectCount = @($Records | Where-Object { $_.Source -eq "npm" -and $_.Direct }).Count
    Write-Output "Direct dependency coverage passed: $nugetDirectCount NuGet and $npmDirectCount npm dependencies."
    exit 0
}

[System.IO.File]::WriteAllText($OutputPath, $GeneratedText, [System.Text.UTF8Encoding]::new($false))
Write-Output "Generated $OutputPath"
if ($MissingDirect.Count -gt 0) {
    Write-Error "Direct dependency inventory is incomplete; see the generated notice file."
    exit 1
}
Write-Output "Flagged $($ReviewItems.Count) licence item(s) for owner review; these do not fail generation."