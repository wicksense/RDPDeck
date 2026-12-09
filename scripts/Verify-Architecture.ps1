[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [Parameter(Mandatory = $true)]
    [ValidateSet("win-x64", "win-arm64")]
    [string]$ExpectedRid
)

$ErrorActionPreference = "Stop"

$MACHINE_I386  = 0x014C
$MACHINE_AMD64 = 0x8664
$MACHINE_ARM64 = 0xAA64
$COMIMAGE_FLAGS_ILONLY        = 0x00000001
$COMIMAGE_FLAGS_32BITREQUIRED = 0x00000002

$expectedMachine = if ($ExpectedRid -eq "win-x64") { $MACHINE_AMD64 } else { $MACHINE_ARM64 }

function Get-MachineName([uint16]$m) {
    switch ($m) {
        $MACHINE_I386  { return "x86/I386 (0x014C)" }
        $MACHINE_AMD64 { return "x64/AMD64 (0x8664)" }
        $MACHINE_ARM64 { return "ARM64 (0xAA64)" }
        default        { return ("Unknown (0x{0:X4})" -f $m) }
    }
}

function Resolve-RvaToOffset([uint32]$rva, $sections) {
    foreach ($sec in $sections) {
        $size = [Math]::Max([uint32]$sec.VirtSize, [uint32]$sec.RawSize)
        if ($rva -ge $sec.VirtAddr -and $rva -lt ($sec.VirtAddr + $size)) {
            return [int]($sec.RawPtr + ($rva - $sec.VirtAddr))
        }
    }
    return -1
}

function Inspect-PeFile([string]$filePath) {
    $bytes = [System.IO.File]::ReadAllBytes($filePath)
    if ($bytes.Length -lt 0x40 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        return $null
    }

    $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
    if ($peOffset + 24 -gt $bytes.Length) { return $null }
    if ($bytes[$peOffset] -ne 0x50 -or $bytes[$peOffset + 1] -ne 0x45 -or $bytes[$peOffset + 2] -ne 0 -or $bytes[$peOffset + 3] -ne 0) {
        return $null
    }

    $coffOffset = $peOffset + 4
    $machine = [BitConverter]::ToUInt16($bytes, $coffOffset)
    $numSections = [BitConverter]::ToUInt16($bytes, $coffOffset + 2)
    $optSize = [BitConverter]::ToUInt16($bytes, $coffOffset + 16)
    $optOffset = $coffOffset + 20

    $subsystem = [uint16]0
    $hasClr = $false
    $ilOnly = $false
    $req32 = $false

    if ($optSize -ge 96 -and ($optOffset + $optSize) -le $bytes.Length) {
        $magic = [BitConverter]::ToUInt16($bytes, $optOffset)
        $subsystem = [BitConverter]::ToUInt16($bytes, $optOffset + 68)

        $ddOffset = -1
        $numRva = [uint32]0
        if ($magic -eq 0x10B) {
            $ddOffset = $optOffset + 96
            $numRva = [BitConverter]::ToUInt32($bytes, $optOffset + 92)
        } elseif ($magic -eq 0x20B) {
            $ddOffset = $optOffset + 112
            $numRva = [BitConverter]::ToUInt32($bytes, $optOffset + 108)
        }

        $sections = @()
        $secBase = $optOffset + $optSize
        for ($i = 0; $i -lt $numSections; $i++) {
            $off = $secBase + ($i * 40)
            if ($off + 40 -gt $bytes.Length) { break }
            $sections += [PSCustomObject]@{
                VirtSize = [BitConverter]::ToUInt32($bytes, $off + 8)
                VirtAddr = [BitConverter]::ToUInt32($bytes, $off + 12)
                RawSize  = [BitConverter]::ToUInt32($bytes, $off + 16)
                RawPtr   = [BitConverter]::ToUInt32($bytes, $off + 20)
            }
        }

        if ($ddOffset -ge 0 -and $numRva -gt 14) {
            $clrEntry = $ddOffset + (14 * 8)
            if ($clrEntry + 8 -le $bytes.Length) {
                $clrRva = [BitConverter]::ToUInt32($bytes, $clrEntry)
                $clrSize = [BitConverter]::ToUInt32($bytes, $clrEntry + 4)
                if ($clrRva -ne 0 -and $clrSize -ge 20) {
                    $hasClr = $true
                    $clrFileOff = Resolve-RvaToOffset $clrRva $sections
                    if ($clrFileOff -ge 0 -and ($clrFileOff + 20) -le $bytes.Length) {
                        $clrFlags = [BitConverter]::ToUInt32($bytes, $clrFileOff + 16)
                        $ilOnly = (($clrFlags -band $COMIMAGE_FLAGS_ILONLY) -ne 0)
                        $req32 = (($clrFlags -band $COMIMAGE_FLAGS_32BITREQUIRED) -ne 0)
                    }
                }
            }
        }
    }

    $isManagedAnyCpu = $hasClr -and $ilOnly -and (-not $req32) -and ($machine -eq $MACHINE_I386) -and $filePath.EndsWith(".dll", [StringComparison]::OrdinalIgnoreCase)

    return [PSCustomObject]@{
        Machine         = $machine
        Subsystem       = $subsystem
        HasClr          = $hasClr
        IsManagedAnyCpu = $isManagedAnyCpu
    }
}

if (-not (Test-Path $PublishDir -PathType Container)) {
    throw "Publish directory not found: $PublishDir"
}

$files = Get-ChildItem -Path $PublishDir -Recurse -File | Where-Object { $_.Extension -in ".exe", ".dll" } | Sort-Object FullName
$appHostFound = $false
$nativeOk = 0
$managedAnyCpu = 0
$mismatches = @()

foreach ($file in $files) {
    $info = Inspect-PeFile $file.FullName
    if ($null -eq $info) { continue }

    $relPath = [System.IO.Path]::GetRelativePath($PublishDir, $file.FullName)
    $machineName = Get-MachineName $info.Machine

    if ($file.Name.Equals("RDPDeck.exe", [StringComparison]::OrdinalIgnoreCase)) {
        $appHostFound = $true
        $subName = if ($info.Subsystem -eq 2) { "WINDOWS_GUI" } elseif ($info.Subsystem -eq 3) { "WINDOWS_CUI" } else { "0x{0:X4}" -f $info.Subsystem }
        Write-Host "  [AppHost]  $relPath : $machineName, Subsystem=$subName"
        if ($info.Machine -ne $expectedMachine) {
            $mismatches += "$relPath : expected $(Get-MachineName $expectedMachine), got $machineName"
        } else {
            $nativeOk++
        }
        continue
    }

    if ($info.IsManagedAnyCpu) {
        $managedAnyCpu++
        continue
    }

    if ($info.Machine -ne $expectedMachine) {
        $mismatches += "$relPath : expected $(Get-MachineName $expectedMachine), got $machineName"
    } else {
        $nativeOk++
    }
}

Write-Host "Verification summary ($ExpectedRid -> $PublishDir): native/arch-specific OK=$nativeOk, managed AnyCPU (ILOnly)=$managedAnyCpu, mismatches=$($mismatches.Count)"

if (-not $appHostFound) {
    throw "RDPDeck.exe apphost was not found in $PublishDir"
}

if ($mismatches.Count -gt 0) {
    Write-Error ("Architecture mismatches detected:`n" + ($mismatches -join "`n"))
    exit 1
}

Write-Host "PASS: All architecture-specific binaries match $(Get-MachineName $expectedMachine)."
