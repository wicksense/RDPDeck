<#
.SYNOPSIS
    Packages pre-built, previously reviewed self-contained RDPDeck ZIP archives into native
    per-user Windows MSI installers (win-x64 or win-arm64) using WiX Toolset v5.0.2 without
    rebuilding or modifying any application binary.

.DESCRIPTION
    1. Verifies the input self-contained ZIP against an optional expected SHA-256 hash.
    2. Extracts the ZIP verbatim and verifies PE machine architecture and bundled notices.
    3. Records an exact per-file SHA-256 manifest for downstream installer verification.
    4. Deterministically generates a WiX payload fragment with stable UUIDv5 component GUIDs
       and HKCU KeyPaths (ICE38/ICE64 compliant).
    5. Compiles the MSI via WiX Toolset v5.0.2 (MS-RL) and audits the resulting MSI database
       (Template architecture, UAC no-elevation WordCount bit, zero HKLM registry rows, zero
       embedded custom-action DLLs, and SHA-256 checksum generation).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Rid,

    [Parameter(Mandatory = $true)]
    [string]$PayloadZip,

    [string]$ExpectedZipSha256 = "",

    [string]$Version = "0.1.0",

    [string]$OutputDir = "",

    [string]$OutputFileName = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "artifacts\installers"
}
else {
    $OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
}
if ([string]::IsNullOrWhiteSpace($OutputFileName)) {
    $OutputFileName = "RDPDeck-$Rid.msi"
}

$resolvedZip = (Resolve-Path $PayloadZip).Path
if (-not (Test-Path $resolvedZip -PathType Leaf)) {
    throw "Payload ZIP not found: $PayloadZip"
}

$targetArch = if ($Rid -eq "win-arm64") { "arm64" } else { "x64" }
$expectedNativeArch = if ($Rid -eq "win-arm64") { "ARM64" } else { "AMD64" }
$expectedTemplate = if ($Rid -eq "win-arm64") { "Arm64;1033" } else { "x64;1033" }

# 1. Verify exact SHA-256 of the reviewed self-contained ZIP before extracting
$actualZipHash = (Get-FileHash -Path $resolvedZip -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "==> Input payload ZIP: $resolvedZip"
Write-Host "    SHA-256: $actualZipHash"
if (-not [string]::IsNullOrWhiteSpace($ExpectedZipSha256)) {
    $expectedNorm = $ExpectedZipSha256.Trim().ToLowerInvariant()
    if ($actualZipHash -ne $expectedNorm) {
        throw "Payload ZIP SHA-256 mismatch! Expected '$expectedNorm', got '$actualZipHash'. Refusing to build installer from unverified binaries."
    }
    Write-Host "    PASS: Input payload ZIP matches expected reviewed SHA-256."
}

# Deterministic RFC 4122 UUIDv5 generator for stable WiX component GUIDs across releases
function New-DeterministicGuid {
    param([string]$Name)
    $nsGuid = [Guid]"a4c9f812-3d51-4e7a-9b62-8c1e4f0d2a35"
    $nsBytes = $nsGuid.ToByteArray()
    # Convert .NET little-endian GUID fields to network byte order
    [Array]::Reverse($nsBytes, 0, 4)
    [Array]::Reverse($nsBytes, 4, 2)
    [Array]::Reverse($nsBytes, 6, 2)

    $nameBytes = [System.Text.Encoding]::UTF8.GetBytes($Name)
    $combined = New-Object byte[] ($nsBytes.Length + $nameBytes.Length)
    [Buffer]::BlockCopy($nsBytes, 0, $combined, 0, $nsBytes.Length)
    [Buffer]::BlockCopy($nameBytes, 0, $combined, $nsBytes.Length, $nameBytes.Length)

    $sha1 = [System.Security.Cryptography.SHA1]::Create()
    try {
        $hash = $sha1.ComputeHash($combined)
    }
    finally {
        $sha1.Dispose()
    }

    $guidBytes = New-Object byte[] 16
    [Array]::Copy($hash, 0, $guidBytes, 0, 16)
    $guidBytes[6] = ($guidBytes[6] -band 0x0F) -bor 0x50 # Version 5
    $guidBytes[8] = ($guidBytes[8] -band 0x3F) -bor 0x80 # RFC 4122 variant

    [Array]::Reverse($guidBytes, 0, 4)
    [Array]::Reverse($guidBytes, 4, 2)
    [Array]::Reverse($guidBytes, 6, 2)

    return ([Guid]::new($guidBytes)).ToString("D").ToUpperInvariant()
}

function Get-SafeIdSuffix {
    param([string]$Text)
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text.ToLowerInvariant())
    $hash = [System.Security.Cryptography.SHA256]::HashData($bytes)
    return ([Convert]::ToHexString($hash)).Substring(0, 16)
}

function Escape-XmlAttribute {
    param([string]$Value)
    return [System.Security.SecurityElement]::Escape($Value)
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$workRoot = Join-Path $OutputDir ("staging-msi-" + $Rid + "-" + $Version + "-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
$payloadDir = Join-Path $workRoot "payload"
$objDir = Join-Path $workRoot "obj"
$binDir = Join-Path $workRoot "bin"
New-Item -ItemType Directory -Path $payloadDir, $objDir, $binDir -Force | Out-Null

try {
    # 2. Extract reviewed self-contained ZIP verbatim (never rebuilding src/)
    Write-Host "==> Extracting reviewed self-contained payload..."
    Expand-Archive -Path $resolvedZip -DestinationPath $payloadDir -Force

    # Verify required application binary & license notices are present and zero dev/test binaries exist
    $requiredFiles = @(
        "RDPDeck.exe",
        "LICENSE",
        "THIRD-PARTY-NOTICES.md",
        "licenses\dotnet-runtime-LICENSE.TXT",
        "licenses\dotnet-runtime-THIRD-PARTY-NOTICES.TXT",
        "licenses\windowsdesktop-LICENSE.TXT"
    )
    foreach ($req in $requiredFiles) {
        if (-not (Test-Path (Join-Path $payloadDir $req) -PathType Leaf)) {
            throw "Required file '$req' is missing from extracted payload ZIP."
        }
    }

    $allFiles = @(Get-ChildItem -Path $payloadDir -Recurse -File | Sort-Object FullName)
    foreach ($f in $allFiles) {
        $rel = $f.FullName.Substring($payloadDir.Length).TrimStart('\', '/')
        if ($rel -match '(?i)(ScreenshotGenerator|\.Tests|xunit|security-review|pending-exclusions)') {
            throw "Forbidden non-production file detected in payload: $rel"
        }
    }

    # Verify PE architecture of every extracted binary using the existing repo verification script
    Write-Host "==> Verifying extracted payload PE architecture ($Rid)..."
    & (Join-Path $repoRoot "scripts\Verify-Architecture.ps1") -PublishDir $payloadDir -ExpectedRid $Rid

    # 3. Record exact per-file SHA-256 manifest for post-install cryptographic identity verification
    $manifestEntries = New-Object System.Collections.Generic.List[object]
    foreach ($f in $allFiles) {
        $rel = $f.FullName.Substring($payloadDir.Length).TrimStart('\', '/').Replace('/', '\')
        $hash = (Get-FileHash -Path $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $manifestEntries.Add([PSCustomObject]@{
            RelativePath = $rel
            Sha256       = $hash
            Length       = $f.Length
        })
    }

    $manifestPath = Join-Path $OutputDir ("payload-manifest-" + $Rid + ".json")
    $manifestDoc = [PSCustomObject]@{
        Rid              = $Rid
        Version          = $Version
        PayloadZipName   = [System.IO.Path]::GetFileName($resolvedZip)
        PayloadZipSha256 = $actualZipHash
        FileCount        = $manifestEntries.Count
        Files            = $manifestEntries
    }
    $manifestDoc | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestPath -Encoding UTF8
    Write-Host "    Wrote payload hash manifest ($($manifestEntries.Count) files): $manifestPath"

    # 4. Generate deterministic WiX v5 payload fragment (GeneratedPayload.wxs)
    $dirIdMap = @{}
    $dirIdMap[""] = "INSTALLFOLDER"
    $subDirs = @(Get-ChildItem -Path $payloadDir -Recurse -Directory | Sort-Object FullName)
    foreach ($d in $subDirs) {
        $relDir = $d.FullName.Substring($payloadDir.Length).TrimStart('\', '/').Replace('/', '\')
        $dirIdMap[$relDir] = "Dir_" + (Get-SafeIdSuffix $relDir)
    }

    # Build nested DirectoryRef XML for all subdirectories under INSTALLFOLDER
    $childrenByParent = @{}
    foreach ($d in $subDirs) {
        $relDir = $d.FullName.Substring($payloadDir.Length).TrimStart('\', '/').Replace('/', '\')
        $parentRel = [System.IO.Path]::GetDirectoryName($relDir)
        if ($null -eq $parentRel) { $parentRel = "" }
        if (-not $childrenByParent.ContainsKey($parentRel)) {
            $childrenByParent[$parentRel] = New-Object System.Collections.Generic.List[string]
        }
        $childrenByParent[$parentRel].Add($relDir)
    }

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
    [void]$sb.AppendLine('  <Fragment>')
    [void]$sb.AppendLine('    <DirectoryRef Id="INSTALLFOLDER">')

    function Write-DirTree {
        param([string]$ParentRel, [int]$Indent)
        if (-not $childrenByParent.ContainsKey($ParentRel)) { return }
        $pad = " " * $Indent
        foreach ($childRel in ($childrenByParent[$ParentRel] | Sort-Object)) {
            $id = $dirIdMap[$childRel]
            $leaf = Escape-XmlAttribute ([System.IO.Path]::GetFileName($childRel))
            if ($childrenByParent.ContainsKey($childRel)) {
                [void]$sb.AppendLine("$pad<Directory Id=`"$id`" Name=`"$leaf`">")
                Write-DirTree -ParentRel $childRel -Indent ($Indent + 2)
                [void]$sb.AppendLine("$pad</Directory>")
            }
            else {
                [void]$sb.AppendLine("$pad<Directory Id=`"$id`" Name=`"$leaf`" />")
            }
        }
    }

    Write-DirTree -ParentRel "" -Indent 6
    [void]$sb.AppendLine('    </DirectoryRef>')
    [void]$sb.AppendLine('  </Fragment>')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('  <Fragment>')
    [void]$sb.AppendLine('    <ComponentGroup Id="PayloadComponents">')

    # Directory cleanup component so every created subdirectory is cleanly removed on uninstall (ICE64)
    $dirsGuid = New-DeterministicGuid "RDPDeck|$Rid|__PayloadDirsCleanup__"
    [void]$sb.AppendLine("      <Component Id=`"PayloadDirsCleanupComponent`" Directory=`"INSTALLFOLDER`" Guid=`"$dirsGuid`">")
    [void]$sb.AppendLine('        <RegistryValue Root="HKCU" Key="Software\RDPDeck\Installer\Files" Name="__PayloadDirs" Type="string" Value="1" KeyPath="yes" />')
    foreach ($d in ($subDirs | Sort-Object { $_.FullName.Length } -Descending)) {
        $relDir = $d.FullName.Substring($payloadDir.Length).TrimStart('\', '/').Replace('/', '\')
        $dirId = $dirIdMap[$relDir]
        [void]$sb.AppendLine("        <RemoveFolder Id=`"Rm_$dirId`" Directory=`"$dirId`" On=`"uninstall`" />")
    }
    [void]$sb.AppendLine('      </Component>')

    foreach ($f in $allFiles) {
        $rel = $f.FullName.Substring($payloadDir.Length).TrimStart('\', '/').Replace('/', '\')
        $parentRel = [System.IO.Path]::GetDirectoryName($rel)
        if ($null -eq $parentRel) { $parentRel = "" }
        $dirId = $dirIdMap[$parentRel]

        $suffix = Get-SafeIdSuffix $rel
        $fileId = if ($rel -ieq "RDPDeck.exe") { "RDPDeckExe" } else { "File_$suffix" }
        $compId = if ($rel -ieq "RDPDeck.exe") { "Comp_RDPDeckExe" } else { "Comp_$suffix" }
        $compGuid = New-DeterministicGuid "RDPDeck|$Rid|$($rel.ToLowerInvariant())"
        $sourceEsc = Escape-XmlAttribute ("`$(var.PayloadDir)\" + $rel)
        $nameEsc = Escape-XmlAttribute $f.Name

        [void]$sb.AppendLine("      <Component Id=`"$compId`" Directory=`"$dirId`" Guid=`"$compGuid`">")
        [void]$sb.AppendLine("        <File Id=`"$fileId`" Name=`"$nameEsc`" Source=`"$sourceEsc`" />")
        [void]$sb.AppendLine("        <RegistryValue Root=`"HKCU`" Key=`"Software\RDPDeck\Installer\Files`" Name=`"$fileId`" Type=`"string`" Value=`"1`" KeyPath=`"yes`" />")
        [void]$sb.AppendLine('      </Component>')
    }

    [void]$sb.AppendLine('    </ComponentGroup>')
    [void]$sb.AppendLine('  </Fragment>')
    [void]$sb.AppendLine('</Wix>')

    $generatedWxs = Join-Path $objDir "GeneratedPayload.wxs"
    [System.IO.File]::WriteAllText($generatedWxs, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "    Generated deterministic WiX payload fragment: $generatedWxs ($($allFiles.Count) file components)"

    # 5. Build MSI using WiX Toolset v5.0.2
    $wixProj = Join-Path $repoRoot "installer\RDPDeck.Installer.wixproj"
    $outputBaseName = [System.IO.Path]::GetFileNameWithoutExtension($OutputFileName)

    $objDirMsBuild = $objDir.Replace('\', '/') + '/'
    $binDirMsBuild = $binDir.Replace('\', '/') + '/'

    Write-Host "==> Building native $targetArch MSI with WiX Toolset v5.0.2..."
    & dotnet build $wixProj `
        -c Release `
        "-p:ProductVersion=$Version" `
        "-p:TargetArch=$targetArch" `
        "-p:ExpectedNativeArch=$expectedNativeArch" `
        "-p:PayloadDir=$payloadDir" `
        "-p:GeneratedPayloadWxs=$generatedWxs" `
        "-p:OutputName=$outputBaseName" `
        "-p:BaseIntermediateOutputPath=$objDirMsBuild" `
        "-p:OutputPath=$binDirMsBuild"

    if ($LASTEXITCODE -ne 0) {
        throw "WiX build failed with exit code $LASTEXITCODE."
    }

    $builtMsi = Get-ChildItem -Path $binDir -Recurse -Filter "$outputBaseName.msi" | Select-Object -First 1
    if ($null -eq $builtMsi) {
        throw "Expected MSI output '$outputBaseName.msi' not found under '$binDir'."
    }

    $finalMsiPath = Join-Path $OutputDir $OutputFileName
    Copy-Item -Path $builtMsi.FullName -Destination $finalMsiPath -Force
    Write-Host "==> Built MSI: $finalMsiPath ($([math]::Round((Get-Item $finalMsiPath).Length / 1MB, 2)) MB)"

    # 6. Static MSI database security & architecture audit via native msi.dll APIs
    Write-Host "==> Auditing built MSI database metadata and tables..."
    if (-not ("RdpDeckMsiAuditor" -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public sealed class RdpDeckMsiAuditor : IDisposable
{
    private const uint ERROR_SUCCESS = 0;
    private const uint ERROR_MORE_DATA = 234;
    private const uint ERROR_NO_MORE_ITEMS = 259;

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabaseW(string szDatabasePath, IntPtr szPersist, out uint phDatabase);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiGetSummaryInformationW(uint hDatabase, string szDatabasePath, uint uiUpdateCount, out uint phSummaryInfo);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiSummaryInfoGetPropertyW(uint hSummaryInfo, uint uiProperty, out uint puiDataType, out int piValue, out long pftValue, StringBuilder szValueBuf, ref uint pcchValueBuf);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenViewW(uint hDatabase, string szQuery, out uint phView);

    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint hView, uint hRecord);

    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(uint hView, out uint phRecord);

    [DllImport("msi.dll")]
    private static extern uint MsiRecordGetFieldCount(uint hRecord);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetStringW(uint hRecord, uint iField, StringBuilder szValueBuf, ref uint pcchValueBuf);

    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(uint hAny);

    private uint _hDb;

    public RdpDeckMsiAuditor(string msiPath)
    {
        uint rc = MsiOpenDatabaseW(msiPath, IntPtr.Zero, out _hDb);
        if (rc != ERROR_SUCCESS)
            throw new InvalidOperationException("MsiOpenDatabaseW failed with error " + rc);
    }

    public string GetSummaryString(uint propId)
    {
        uint rc = MsiGetSummaryInformationW(_hDb, null, 0, out uint hSum);
        if (rc != ERROR_SUCCESS)
            throw new InvalidOperationException("MsiGetSummaryInformationW failed with error " + rc);
        try
        {
            uint len = 512;
            var sb = new StringBuilder((int)len);
            rc = MsiSummaryInfoGetPropertyW(hSum, propId, out _, out _, out _, sb, ref len);
            if (rc == ERROR_MORE_DATA)
            {
                len += 1;
                sb = new StringBuilder((int)len);
                rc = MsiSummaryInfoGetPropertyW(hSum, propId, out _, out _, out _, sb, ref len);
            }
            if (rc != ERROR_SUCCESS)
                throw new InvalidOperationException("MsiSummaryInfoGetPropertyW(" + propId + ") failed with error " + rc);
            return sb.ToString();
        }
        finally
        {
            MsiCloseHandle(hSum);
        }
    }

    public int GetSummaryInt(uint propId)
    {
        uint rc = MsiGetSummaryInformationW(_hDb, null, 0, out uint hSum);
        if (rc != ERROR_SUCCESS)
            throw new InvalidOperationException("MsiGetSummaryInformationW failed with error " + rc);
        try
        {
            uint len = 0;
            rc = MsiSummaryInfoGetPropertyW(hSum, propId, out _, out int val, out _, null, ref len);
            if (rc != ERROR_SUCCESS)
                throw new InvalidOperationException("MsiSummaryInfoGetPropertyW(" + propId + ") failed with error " + rc);
            return val;
        }
        finally
        {
            MsiCloseHandle(hSum);
        }
    }

    public string[][] Query(string sql)
    {
        var rows = new List<string[]>();
        uint rc = MsiDatabaseOpenViewW(_hDb, sql, out uint hView);
        if (rc != ERROR_SUCCESS)
            throw new InvalidOperationException("MsiDatabaseOpenViewW failed (" + rc + ") for SQL: " + sql);
        try
        {
            rc = MsiViewExecute(hView, 0);
            if (rc != ERROR_SUCCESS)
                throw new InvalidOperationException("MsiViewExecute failed (" + rc + ") for SQL: " + sql);

            while (true)
            {
                rc = MsiViewFetch(hView, out uint hRec);
                if (rc == ERROR_NO_MORE_ITEMS) break;
                if (rc != ERROR_SUCCESS)
                    throw new InvalidOperationException("MsiViewFetch failed (" + rc + ") for SQL: " + sql);
                try
                {
                    uint count = MsiRecordGetFieldCount(hRec);
                    var vals = new string[count];
                    for (uint i = 1; i <= count; i++)
                    {
                        uint len = 256;
                        var sb = new StringBuilder((int)len);
                        uint grc = MsiRecordGetStringW(hRec, i, sb, ref len);
                        if (grc == ERROR_MORE_DATA)
                        {
                            len += 1;
                            sb = new StringBuilder((int)len);
                            grc = MsiRecordGetStringW(hRec, i, sb, ref len);
                        }
                        if (grc != ERROR_SUCCESS)
                            throw new InvalidOperationException("MsiRecordGetStringW failed (" + grc + ")");
                        vals[i - 1] = sb.ToString();
                    }
                    rows.Add(vals);
                }
                finally
                {
                    MsiCloseHandle(hRec);
                }
            }
        }
        finally
        {
            MsiCloseHandle(hView);
        }
        return rows.ToArray();
    }

    public void Dispose()
    {
        if (_hDb != 0)
        {
            MsiCloseHandle(_hDb);
            _hDb = 0;
        }
    }
}
'@
    }

    $auditor = [RdpDeckMsiAuditor]::new($finalMsiPath)
    try {
        $template = $auditor.GetSummaryString(7)   # PID_TEMPLATE
        $wordCount = $auditor.GetSummaryInt(15)    # PID_WORDCOUNT
        Write-Host "    MSI SummaryInformation Template : $template"
        Write-Host "    MSI SummaryInformation WordCount: $wordCount (NoElevationBit=$((($wordCount -band 8) -ne 0)))"

        if ($template -ne $expectedTemplate) {
            throw "MSI Template mismatch: expected '$expectedTemplate', got '$template'."
        }
        if (($wordCount -band 8) -eq 0) {
            throw "MSI does not have UAC no-elevation flag (WordCount bit 8) set; per-user standard installation requires bit 8."
        }

        $props = @{}
        $propRows = $auditor.Query('SELECT `Property`, `Value` FROM `Property`')
        for ($idx = 0; $idx -lt $propRows.Length; $idx++) {
            $row = $propRows[$idx]
            $props[$row[0]] = $row[1]
        }

        if ($props.ContainsKey("ALLUSERS")) {
            throw "Per-user MSI must NOT define ALLUSERS property (found ALLUSERS=$($props['ALLUSERS']))."
        }
        if ($props["UpgradeCode"] -ne "{E3F84C6A-7B21-4D8F-9C42-6E5A8B1F3D90}") {
            throw "Unexpected UpgradeCode: $($props['UpgradeCode'])"
        }
        if ($props["ProductVersion"] -ne $Version) {
            throw "Unexpected ProductVersion: $($props['ProductVersion'])"
        }
        Write-Host "    UpgradeCode=$($props['UpgradeCode']), ProductVersion=$($props['ProductVersion']), ALLUSERS=<absent>"

        # Assert ZERO HKLM registry writes (Root=2)
        $hklmRows = $auditor.Query('SELECT `Registry`, `Root`, `Key`, `Name` FROM `Registry` WHERE `Root` = 2')
        if ($hklmRows.Length -gt 0) {
            throw "Per-user MSI contains $($hklmRows.Length) HKLM registry write(s)!"
        }
        Write-Host "    PASS: Zero HKLM rows in Registry table (all writes strictly HKCU)."

        # Audit Binary table: ensure zero embedded DLL or EXE custom action binaries
        $binaryRows = $auditor.Query('SELECT `Name` FROM `Binary`')
        $binaryNames = New-Object System.Collections.Generic.List[string]
        for ($idx = 0; $idx -lt $binaryRows.Length; $idx++) {
            $bName = $binaryRows[$idx][0]
            $binaryNames.Add($bName)
            if ($bName -match '(?i)(\.dll|\.exe|Wix4UtilCA|WixUIValidatePath|uica)') {
                throw "Unexpected executable/DLL binary found in MSI Binary table: $bName"
            }
        }
        Write-Host "    Binary table entries ($($binaryNames.Count)): $($binaryNames -join ', ')"
        Write-Host "    PASS: Zero custom-action DLLs/EXEs in Binary table."

        # Audit CustomAction table
        $caRows = $auditor.Query('SELECT `Action`, `Type`, `Source`, `Target` FROM `CustomAction`')
        Write-Host "    CustomAction table ($($caRows.Length) entries):"
        for ($idx = 0; $idx -lt $caRows.Length; $idx++) {
            $ca = $caRows[$idx]
            Write-Host "      - Action=$($ca[0]) Type=$($ca[1]) Source=$($ca[2]) Target=$($ca[3])"
            $baseType = ([int]$ca[1]) -band 0x3F
            if ($baseType -in @(1, 2, 5, 6, 17, 21, 22, 37, 38, 53, 54)) {
                throw "Disallowed DLL or script CustomAction detected: $($ca[0]) (Type=$($ca[1]))"
            }
        }
        Write-Host "    PASS: CustomAction table audited cleanly (zero DLL or script custom actions)."
    }
    finally {
        $auditor.Dispose()
    }

    # 7. Generate SHA-256 checksum
    $msiHash = (Get-FileHash -Path $finalMsiPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $shaFile = Join-Path $OutputDir ("SHA256SUMS-installer-" + $Rid + ".txt")
    "$msiHash  $OutputFileName" | Set-Content -Path $shaFile -Encoding UTF8
    Write-Host "==> MSI SHA-256: $msiHash  $OutputFileName"
}
finally {
    if (Test-Path $workRoot) {
        Remove-Item -Path $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
