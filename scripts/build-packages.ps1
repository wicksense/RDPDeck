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

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$rids = if ($Rid -eq "all") { @("win-x64", "win-arm64") } else { @($Rid) }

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

    Write-Host "==> Verifying PE architecture for $pkgName..."
    & $verifyScript -PublishDir $stageDir -ExpectedRid $targetRid
    if ($LASTEXITCODE -ne 0) {
        throw "Architecture verification failed for $pkgName"
    }

    Write-Host "==> Creating ZIP package: $zipPath"
    Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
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
