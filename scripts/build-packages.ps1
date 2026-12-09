[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64", "all")]
    [string]$Rid = "all",

    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "artifacts\packages"
}

$project = Join-Path $repoRoot "src\RDPDeck\RDPDeck.csproj"
$verifyScript = Join-Path $PSScriptRoot "Verify-Architecture.ps1"

$nugetLine = (& dotnet nuget locals global-packages --list) | Select-Object -First 1
$nugetGlobalPackages = ($nugetLine -replace '^global-packages:\s*', '').Trim()
$dotnetCmd = Get-Command dotnet
$dotnetRootDir = Split-Path -Parent $dotnetCmd.Source

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$rids = if ($Rid -eq "all") { @("win-x64", "win-arm64") } else { @($Rid) }

function Get-RuntimePackVersion([object]$depsObj, [string]$prefix) {
    foreach ($prop in $depsObj.libraries.PSObject.Properties) {
        if ($prop.Name.StartsWith("$prefix/", [System.StringComparison]::OrdinalIgnoreCase)) {
            return $prop.Name.Substring($prefix.Length + 1)
        }
    }
    return $null
}

function Find-PackFile([string]$packId, [string]$version, [string[]]$candidateNames) {
    $roots = @(
        (Join-Path (Join-Path $nugetGlobalPackages $packId.ToLowerInvariant()) $version),
        (Join-Path (Join-Path (Join-Path $dotnetRootDir "packs") $packId) $version)
    )
    foreach ($root in $roots) {
        foreach ($name in $candidateNames) {
            $path = Join-Path $root $name
            if ((Test-Path -LiteralPath $path -PathType Leaf) -and ((Get-Item -LiteralPath $path).Length -gt 0)) {
                return $path
            }
        }
    }
    return $null
}

function Copy-RuntimeLicenses([string]$stageDir, [string]$targetRid) {
    $depsPath = Join-Path $stageDir "RDPDeck.deps.json"
    if (-not (Test-Path -LiteralPath $depsPath)) {
        throw "Could not find $depsPath to identify redistributed runtime pack versions."
    }

    $depsObj = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    $netcorePack = "Microsoft.NETCore.App.Runtime.$targetRid"
    $desktopPack = "Microsoft.WindowsDesktop.App.Runtime.$targetRid"

    $netcoreVer = Get-RuntimePackVersion $depsObj "runtimepack.$netcorePack"
    $desktopVer = Get-RuntimePackVersion $depsObj "runtimepack.$desktopPack"

    if ([string]::IsNullOrWhiteSpace($netcoreVer) -or [string]::IsNullOrWhiteSpace($desktopVer)) {
        throw "Could not resolve redistributed runtime pack versions from $depsPath."
    }

    $licensesDir = Join-Path $stageDir "licenses"
    New-Item -ItemType Directory -Force -Path $licensesDir | Out-Null

    $required = @(
        @{ Pack = $netcorePack; Ver = $netcoreVer; Names = @("LICENSE.TXT", "LICENSE.txt", "LICENSE"); Dest = "dotnet-runtime-LICENSE.TXT" },
        @{ Pack = $netcorePack; Ver = $netcoreVer; Names = @("THIRD-PARTY-NOTICES.TXT", "THIRD-PARTY-NOTICES.txt"); Dest = "dotnet-runtime-THIRD-PARTY-NOTICES.TXT" },
        @{ Pack = $desktopPack; Ver = $desktopVer; Names = @("LICENSE", "LICENSE.TXT", "LICENSE.txt"); Dest = "windowsdesktop-LICENSE.TXT" }
    )

    foreach ($item in $required) {
        $src = Find-PackFile $item.Pack $item.Ver $item.Names
        if (-not $src) {
            throw "Missing required runtime license/notice file for $($item.Pack) $($item.Ver) (checked $($item.Names -join ', '))"
        }

        $dst = Join-Path $licensesDir $item.Dest
        Copy-Item -LiteralPath $src -Destination $dst -Force
        $size = (Get-Item -LiteralPath $dst).Length
        Write-Host "    Bundled $($item.Dest) ($size bytes) from $($item.Pack) $($item.Ver)"
    }
}

function Test-ZipContents([string]$zipPath, [bool]$selfContained) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entries = @{}
        foreach ($entry in $archive.Entries) {
            $normalized = $entry.FullName.Replace('\', '/')
            $entries[$normalized] = $entry.Length
        }

        $required = @("LICENSE", "THIRD-PARTY-NOTICES.md")
        if ($selfContained) {
            $required += @(
                "licenses/dotnet-runtime-LICENSE.TXT",
                "licenses/dotnet-runtime-THIRD-PARTY-NOTICES.TXT",
                "licenses/windowsdesktop-LICENSE.TXT"
            )
        }

        foreach ($req in $required) {
            if (-not $entries.ContainsKey($req) -or $entries[$req] -le 0) {
                throw "ZIP package '$zipPath' is missing required non-empty file '$req'."
            }
        }

        $forbidden = @("ScreenshotGenerator", ".Tests.", "xunit")
        foreach ($name in $entries.Keys) {
            foreach ($bad in $forbidden) {
                if ($name.IndexOf($bad, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    throw "ZIP package '$zipPath' contains forbidden non-production file '$name'."
                }
            }
        }

        Write-Host "    Verified ZIP notices & isolation for $zipPath ($($required.Count) required notice files present)"
    }
    finally {
        $archive.Dispose()
    }
}

function Publish-Variant([string]$targetRid, [bool]$selfContained, [string]$suffix) {
    $pkgName = "RDPDeck-$targetRid$suffix"
    $stageDir = Join-Path $OutputDir "staging\$pkgName"
    $zipPath = Join-Path $OutputDir "$pkgName.zip"

    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    if (Test-Path $zipPath)  { Remove-Item -Force $zipPath }

    Write-Host "`n==> Publishing $pkgName (SelfContained=$selfContained)..."
    $scArg = if ($selfContained) { "true" } else { "false" }

    dotnet publish $project `
        -c Release `
        -r $targetRid `
        --self-contained $scArg `
        -p:PublishTrimmed=false `
        -p:PublishAot=false `
        -p:PublishSingleFile=false `
        -p:DebugSymbols=false `
        -p:DebugType=None `
        -o $stageDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $pkgName"
    }

    Copy-Item (Join-Path $repoRoot "LICENSE") (Join-Path $stageDir "LICENSE")
    Copy-Item (Join-Path $repoRoot "THIRD-PARTY-NOTICES.md") (Join-Path $stageDir "THIRD-PARTY-NOTICES.md")
    $readme = Join-Path $repoRoot "README.md"
    if (Test-Path $readme) {
        Copy-Item $readme (Join-Path $stageDir "README.md")
    }

    if ($selfContained) {
        Write-Host "==> Bundling redistributed .NET runtime license & third-party notice texts (RDP-009)..."
        Copy-RuntimeLicenses -stageDir $stageDir -targetRid $targetRid
    }

    Write-Host "==> Verifying PE architecture for $pkgName..."
    & $verifyScript -PublishDir $stageDir -ExpectedRid $targetRid
    if ($LASTEXITCODE -ne 0) {
        throw "Architecture verification failed for $pkgName"
    }

    Write-Host "==> Creating ZIP package: $zipPath"
    Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

    Test-ZipContents -zipPath $zipPath -selfContained $selfContained
}

foreach ($r in $rids) {
    Publish-Variant -targetRid $r -selfContained $false -suffix ""
    Publish-Variant -targetRid $r -selfContained $true  -suffix "-self-contained"
}

$stagingRoot = Join-Path $OutputDir "staging"
if (Test-Path $stagingRoot) {
    Remove-Item -Recurse -Force $stagingRoot
}

$checksumName = if ($Rid -eq "all") { "SHA256SUMS.txt" } else { "SHA256SUMS-$Rid.txt" }
$checksumPath = Join-Path $OutputDir $checksumName
$zipFilter = if ($Rid -eq "all") { "RDPDeck-*.zip" } else { "RDPDeck-$Rid*.zip" }

$lines = Get-ChildItem -Path $OutputDir -Filter $zipFilter | Sort-Object Name | ForEach-Object {
    $hash = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($_.Name)"
}

$lines | Set-Content -Path $checksumPath -Encoding utf8NoBOM
Write-Host "`nSHA-256 checksums ($checksumPath):"
$lines | ForEach-Object { Write-Host "  $_" }
