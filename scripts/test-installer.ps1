<#
.SYNOPSIS
    End-to-end automated verification harness for native x64 and ARM64 RDPDeck Windows MSI installers.

.DESCRIPTION
    Executes every install, reinstall, upgrade, uninstall, app-launch, and wrong-architecture test
    under a genuine non-elevated standard-user Medium Integrity token (SaferComputeTokenFromLevel
    SAFER_LEVELID_NORMALUSER, stripping BUILTIN\Administrators and elevated privileges) and verifies:
      1. Standard-user token enforcement (IsInRole(Administrator) == False).
      2. Default per-user installation (%LOCALAPPDATA%\Programs\RDPDeck\) with zero elevation.
      3. 100% file-by-file SHA-256 identity against the previously reviewed self-contained ZIP manifest
         (including all application & .NET 10 runtime license notices).
      4. Start Menu shortcut creation & target verification; Desktop shortcut & Startup disabled by default.
      5. Windows Installed Apps (HKCU Uninstall) registration and zero HKLM Uninstall writes.
      6. Native installed RDPDeck.exe startup and native process architecture (IsWow64Process2:
         processMachine == 0, nativeMachine == AMD64 or ARM64 — no x64 emulation on ARM64).
      7. Reinstall and MajorUpgrade (0.1.0 -> 0.1.1) preserving config, backups, and portable coexistence.
      8. Clean uninstallation removing install folder, shortcuts, and Installed Apps entry while
         preserving %LOCALAPPDATA%\RDPDeck\ config/backups and portable installations/startup entries.
      9. Optional Desktop shortcut & Startup registration (INSTALL_DESKTOP_SHORTCUT=1 INSTALL_STARTUP=1),
         upgrade preservation, and clean uninstall removal.
     10. App-enabled startup registration cleanup on uninstall (when HKCU\...\Run\RDPDeck points to
         the uninstalled executable).
     11. Wrong-architecture MSI refusal (x64 MSI refused on ARM64; ARM64 MSI refused on x64).
     12. Zero unexpected modifications to HKCU\Software\Microsoft\Terminal Server Client, Windows
         Services, Scheduled Tasks, or HKLM Uninstall.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Rid,

    [Parameter(Mandatory = $true)]
    [string]$MsiPath,

    [Parameter(Mandatory = $true)]
    [string]$WrongArchMsiPath,

    [Parameter(Mandatory = $true)]
    [string]$PayloadManifestPath,

    [Parameter(Mandatory = $true)]
    [string]$ReviewedPayloadZip,

    [Parameter(Mandatory = $true)]
    [string]$ExpectedZipSha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$MsiPath = (Resolve-Path $MsiPath).Path
$WrongArchMsiPath = (Resolve-Path $WrongArchMsiPath).Path
$PayloadManifestPath = (Resolve-Path $PayloadManifestPath).Path
$ReviewedPayloadZip = (Resolve-Path $ReviewedPayloadZip).Path

$expectedNativeMachine = if ($Rid -eq "win-arm64") { [uint16]0xAA64 } else { [uint16]0x8664 }
$installDir = Join-Path $env:LOCALAPPDATA "Programs\RDPDeck"
$startMenuLnk = Join-Path ([Environment]::GetFolderPath("Programs")) "RDPDeck.lnk"
$desktopLnk = Join-Path ([Environment]::GetFolderPath("Desktop")) "RDPDeck.lnk"
$runKeyPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$hkcuUninstallPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall"
$hklmUninstallPath = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall"
$rdcRegPath = "HKCU:\Software\Microsoft\Terminal Server Client"
$userDataDir = Join-Path $env:LOCALAPPDATA "RDPDeck"

$testTemp = Join-Path $env:TEMP ("rdpdeck-msi-verify-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Path $testTemp -Force | Out-Null

# Win32 helper for genuine non-elevated Medium Integrity standard-user execution & IsWow64Process2 checks
$nativeHelperCode = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class RdpDeckStdUserRunner
{
    private const uint SAFER_SCOPEID_USER = 2;
    private const uint SAFER_LEVELID_NORMALUSER = 0x20000;
    private const uint SAFER_LEVEL_OPEN = 1;
    private const uint SE_GROUP_INTEGRITY = 0x00000020;
    private const int TokenIntegrityLevel = 25;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint INFINITE = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SaferCreateLevel(uint dwScopeId, uint dwLevelId, uint openFlags, out IntPtr pLevelHandle, IntPtr lpReserved);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SaferComputeTokenFromLevel(IntPtr levelHandle, IntPtr inAccessToken, out IntPtr outAccessToken, uint dwFlags, IntPtr lpReserved);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SaferCloseLevel(IntPtr hLevelHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSidToSidW(string stringSid, out IntPtr sid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetLengthSid(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process2(IntPtr hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

    private static IntPtr CreateStandardUserToken()
    {
        if (!SaferCreateLevel(SAFER_SCOPEID_USER, SAFER_LEVELID_NORMALUSER, SAFER_LEVEL_OPEN, out var hLevel, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SaferCreateLevel failed.");
        try
        {
            if (!SaferComputeTokenFromLevel(hLevel, IntPtr.Zero, out var hToken, 0, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SaferComputeTokenFromLevel failed.");

            // Explicitly set Medium Integrity (S-1-16-8192)
            if (!ConvertStringSidToSidW("S-1-16-8192", out var pMediumSid))
            {
                CloseHandle(hToken);
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ConvertStringSidToSidW failed.");
            }
            try
            {
                var label = new TOKEN_MANDATORY_LABEL
                {
                    Label = new SID_AND_ATTRIBUTES { Sid = pMediumSid, Attributes = SE_GROUP_INTEGRITY }
                };
                var labelSize = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
                var totalLen = labelSize + (int)GetLengthSid(pMediumSid);
                var pLabel = Marshal.AllocHGlobal(totalLen);
                try
                {
                    Marshal.StructureToPtr(label, pLabel, false);
                    if (!SetTokenInformation(hToken, TokenIntegrityLevel, pLabel, totalLen))
                    {
                        CloseHandle(hToken);
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(TokenIntegrityLevel) failed.");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pLabel);
                }
            }
            finally
            {
                LocalFree(pMediumSid);
            }

            return hToken;
        }
        finally
        {
            SaferCloseLevel(hLevel);
        }
    }

    public static int RunAndWait(string commandLine, string workingDirectory, int timeoutMs = 180000)
    {
        var hToken = CreateStandardUserToken();
        try
        {
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            if (!CreateProcessAsUserW(
                hToken, null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, workingDirectory, ref si, out var pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUserW failed for: " + commandLine);
            }

            try
            {
                var wait = WaitForSingleObject(pi.hProcess, (uint)timeoutMs);
                if (wait != 0)
                {
                    TerminateProcess(pi.hProcess, 1);
                    throw new TimeoutException("Process timed out after " + timeoutMs + " ms: " + commandLine);
                }

                if (!GetExitCodeProcess(pi.hProcess, out var exitCode))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess failed.");
                return unchecked((int)exitCode);
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            CloseHandle(hToken);
        }
    }

    public static string LaunchAppAndVerifyNativeArch(string exePath, string workingDirectory, ushort expectedNativeMachine, int stayAliveMs = 3000)
    {
        var hToken = CreateStandardUserToken();
        try
        {
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            var cmd = "\"" + exePath + "\"";
            if (!CreateProcessAsUserW(
                hToken, exePath, cmd, IntPtr.Zero, IntPtr.Zero, false,
                CREATE_UNICODE_ENVIRONMENT, IntPtr.Zero, workingDirectory, ref si, out var pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUserW failed launching app: " + exePath);
            }

            try
            {
                var wait = WaitForSingleObject(pi.hProcess, (uint)stayAliveMs);
                if (wait == 0)
                {
                    GetExitCodeProcess(pi.hProcess, out var earlyCode);
                    throw new InvalidOperationException("Installed RDPDeck.exe exited prematurely with code " + earlyCode);
                }

                if (!IsWow64Process2(pi.hProcess, out var processMachine, out var nativeMachine))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "IsWow64Process2 failed.");

                if (processMachine != 0)
                    throw new InvalidOperationException(string.Format("Installed RDPDeck.exe is running under WoW64/emulation! processMachine=0x{0:X4}, nativeMachine=0x{1:X4}", processMachine, nativeMachine));

                if (nativeMachine != expectedNativeMachine)
                    throw new InvalidOperationException(string.Format("Unexpected nativeMachine 0x{0:X4} (expected 0x{1:X4})", nativeMachine, expectedNativeMachine));

                return string.Format("PID={0}, processMachine=0x{1:X4} (Native/Non-Emulated), nativeMachine=0x{2:X4}", pi.dwProcessId, processMachine, nativeMachine);
            }
            finally
            {
                try { TerminateProcess(pi.hProcess, 0); } catch { }
                WaitForSingleObject(pi.hProcess, 5000);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            CloseHandle(hToken);
        }
    }
}
'@

Add-Type -TypeDefinition $nativeHelperCode

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
}

function Assert-MsiExitZero {
    param($Result, [string]$Context)
    if ($Result.ExitCode -ne 0) {
        Write-Host "  [MSI FAILURE LOG TAIL: $($Result.LogPath)]"
        if (Test-Path $Result.LogPath) {
            Get-Content -Path $Result.LogPath -Tail 80 | ForEach-Object { Write-Host "    $_" }
        }
        throw "ASSERTION FAILED: $Context (exit code $($Result.ExitCode))."
    }
}

function Get-ShortcutInfo {
    param([string]$LnkPath)
    $wsh = New-Object -ComObject WScript.Shell
    try {
        $sc = $wsh.CreateShortcut($LnkPath)
        return [PSCustomObject]@{
            TargetPath       = $sc.TargetPath
            WorkingDirectory = $sc.WorkingDirectory
            Description      = $sc.Description
        }
    }
    finally {
        [System.Runtime.InteropServices.Marshal]::ReleaseComObject($wsh) | Out-Null
    }
}

function Get-RdpDeckUninstallEntries {
    param([string]$RootPath)
    $matches = @()
    if (Test-Path $RootPath) {
        foreach ($item in (Get-ChildItem -Path $RootPath -ErrorAction SilentlyContinue)) {
            $props = Get-ItemProperty -Path $item.PSPath -ErrorAction SilentlyContinue
            if ($null -ne $props -and $props.PSObject.Properties["DisplayName"] -and $props.DisplayName -eq "RDPDeck") {
                $matches += $props
            }
        }
    }
    return ,$matches
}

function Get-RegistryTreeSnapshot {
    param([string]$Path)
    if (-not (Test-Path $Path)) { return "<ABSENT>" }
    $lines = New-Object System.Collections.Generic.List[string]
    $keys = @($Path) + @(Get-ChildItem -Path $Path -Recurse -ErrorAction SilentlyContinue | ForEach-Object { $_.PSPath })
    foreach ($k in ($keys | Sort-Object)) {
        $lines.Add("KEY:$k")
        $item = Get-Item -Path $k -ErrorAction SilentlyContinue
        if ($null -ne $item) {
            foreach ($vn in ($item.GetValueNames() | Sort-Object)) {
                $val = $item.GetValue($vn, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                $kind = $item.GetValueKind($vn)
                $serialized = if ($val -is [byte[]]) { [Convert]::ToHexString($val) } else { [string]$val }
                $lines.Add("  VAL:$vn|$kind|$serialized")
            }
        }
    }
    return ($lines -join "`n")
}

function Get-StartupRunValue {
    if (-not (Test-Path $runKeyPath)) { return $null }
    $item = Get-Item -Path $runKeyPath -ErrorAction SilentlyContinue
    if ($null -eq $item) { return $null }
    return $item.GetValue("RDPDeck", $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
}

function Invoke-MsiStdUser {
    param([string]$Arguments, [string]$LogName)
    $logPath = Join-Path $testTemp $LogName
    $msiexec = Join-Path $env:SystemRoot "System32\msiexec.exe"
    $cmd = "`"$msiexec`" $Arguments /qn /l*v `"$logPath`""
    Write-Host "  [StdUser] $cmd"
    $code = [RdpDeckStdUserRunner]::RunAndWait($cmd, $testTemp)
    return [PSCustomObject]@{ ExitCode = $code; LogPath = $logPath }
}

function Verify-InstalledPayloadHashes {
    param($Manifest, [string]$InstalledRoot)
    Assert-True (Test-Path $InstalledRoot -PathType Container) "Install directory missing: $InstalledRoot"
    $installedFiles = @(Get-ChildItem -Path $InstalledRoot -Recurse -File | Sort-Object FullName)
    Assert-True ($installedFiles.Count -eq [int]$Manifest.FileCount) "Installed file count mismatch: expected $($Manifest.FileCount), found $($installedFiles.Count)"

    $actualMap = @{}
    foreach ($f in $installedFiles) {
        $rel = $f.FullName.Substring($InstalledRoot.Length).TrimStart('\', '/').Replace('/', '\')
        $actualMap[$rel] = (Get-FileHash -Path $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }

    foreach ($entry in $Manifest.Files) {
        $rel = [string]$entry.RelativePath
        Assert-True ($actualMap.ContainsKey($rel)) "Missing installed file: $rel"
        Assert-True ($actualMap[$rel] -eq [string]$entry.Sha256) "SHA-256 mismatch for installed file '$rel': expected $($entry.Sha256), got $($actualMap[$rel])"
    }
    Write-Host "  PASS: All $($Manifest.FileCount)/$($Manifest.FileCount) installed files match reviewed ZIP SHA-256 hashes verbatim."
}

$manifest = Get-Content -Path $PayloadManifestPath -Raw | ConvertFrom-Json

# Track whether we need to restore baseline fixtures on exit
$backupRdcBefore = Get-RegistryTreeSnapshot $rdcRegPath
$servicesBefore = @(Get-Service | Select-Object -ExpandProperty Name | Sort-Object) -join ","
$tasksBefore = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Select-Object -ExpandProperty TaskName | Sort-Object) -join ","
$hklmUninstallBefore = @(Get-RdpDeckUninstallEntries $hklmUninstallPath).Count
$configPreexisted = Test-Path $userDataDir
$startupBefore = Get-StartupRunValue

$upgradeMsi011 = $null
$portableDir = Join-Path $testTemp "PortableRDPDeck"

try {
    # =========================================================================
    # 0. Verify non-elevated Standard-User token drops Administrators privilege
    # =========================================================================
    Write-Host "`n==> [Test 0] Verifying non-elevated standard-user token..."
    $probeOut = Join-Path $testTemp "stduser-probe.txt"
    $pwshExe = (Get-Process -Id $PID).Path
    $probeCmd = "`"$pwshExe`" -NoProfile -Command `"`$isAdmin = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator); Set-Content -Path '$probeOut' -Value `$isAdmin`""
    $probeCode = [RdpDeckStdUserRunner]::RunAndWait($probeCmd, $testTemp)
    Assert-True ($probeCode -eq 0) "Standard-user token probe failed with code $probeCode"
    $isAdminText = (Get-Content -Path $probeOut -Raw).Trim()
    Assert-True ($isAdminText -eq "False") "Expected non-elevated token (IsAdmin=False), got '$isAdminText'"
    Write-Host "  PASS: Verified child execution token is non-elevated standard user (IsInRole(Administrator)=False)."

    # Seed pre-existing user configuration, local backup, and simulated portable installation
    $backupDir = Join-Path $userDataDir "Backups\RdcHistory"
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    $seedConfigPath = Join-Path $userDataDir "config.json"
    $seedBackupPath = Join-Path $backupDir "rdc-mru-backup-seed.json"
    '{"schemaVersion":1,"connections":[],"groups":[],"preferences":{"autoDiscoverRdcHistory":false}}' | Set-Content -Path $seedConfigPath -Encoding UTF8
    '{"schemaVersion":1,"backupId":"seed01","targetEndpoint":"lab-preserve.example","entries":[{"valueName":"MRU0","valueKind":"String","endpointValue":"lab-preserve.example"}]}' | Set-Content -Path $seedBackupPath -Encoding UTF8
    $seedConfigHash = (Get-FileHash -Path $seedConfigPath -Algorithm SHA256).Hash
    $seedBackupHash = (Get-FileHash -Path $seedBackupPath -Algorithm SHA256).Hash

    New-Item -ItemType Directory -Path $portableDir -Force | Out-Null
    $portableExe = Join-Path $portableDir "RDPDeck.exe"
    "portable-sentinel-marker" | Set-Content -Path $portableExe -Encoding UTF8
    $portableHash = (Get-FileHash -Path $portableExe -Algorithm SHA256).Hash
    if (-not (Test-Path $runKeyPath)) { New-Item -Path $runKeyPath -Force | Out-Null }
    Set-ItemProperty -Path $runKeyPath -Name "RDPDeck" -Value "`"$portableExe`"" -Type String

    # =========================================================================
    # 1. Default Standard-User Installation (no elevation, defaults)
    # =========================================================================
    Write-Host "`n==> [Test 1] Default standard-user installation (%LOCALAPPDATA%\Programs\RDPDeck\)..."
    $res1 = Invoke-MsiStdUser -Arguments "/i `"$MsiPath`"" -LogName "01-default-install.log"
    Assert-MsiExitZero -Result $res1 -Context "Default install failed"

    Verify-InstalledPayloadHashes -Manifest $manifest -InstalledRoot $installDir

    Assert-True (Test-Path $startMenuLnk -PathType Leaf) "Start Menu shortcut not created: $startMenuLnk"
    $smSc = Get-ShortcutInfo $startMenuLnk
    Assert-True ($smSc.TargetPath -ieq (Join-Path $installDir "RDPDeck.exe")) "Start Menu shortcut target mismatch: $($smSc.TargetPath)"
    Write-Host "  PASS: Start Menu shortcut verified -> $($smSc.TargetPath)"

    Assert-True (-not (Test-Path $desktopLnk)) "Desktop shortcut should NOT be created by default."
    Write-Host "  PASS: Desktop shortcut absent by default."

    Assert-True ((Get-StartupRunValue) -eq "`"$portableExe`"") "Default install modified pre-existing portable HKCU\...\Run\RDPDeck! Got: $(Get-StartupRunValue)"
    Write-Host "  PASS: Windows sign-in startup disabled by default; portable Run entry untouched."

    $hkcuEntries = @(Get-RdpDeckUninstallEntries $hkcuUninstallPath)
    Assert-True ($hkcuEntries.Count -eq 1) "Expected 1 HKCU Installed Apps entry, found $($hkcuEntries.Count)"
    Assert-True ($hkcuEntries[0].DisplayVersion -eq "0.1.0") "Expected DisplayVersion 0.1.0, got $($hkcuEntries[0].DisplayVersion)"
    Assert-True (@(Get-RdpDeckUninstallEntries $hklmUninstallPath).Count -eq $hklmUninstallBefore) "Per-user MSI must NOT create HKLM Uninstall entries!"
    Write-Host "  PASS: Windows Installed Apps registered per-user (DisplayVersion=0.1.0; zero HKLM entries)."

    Assert-True ((Get-FileHash $seedConfigPath -Algorithm SHA256).Hash -eq $seedConfigHash) "config.json altered during install!"
    Assert-True ((Get-FileHash $seedBackupPath -Algorithm SHA256).Hash -eq $seedBackupHash) "RDC backup altered during install!"
    Assert-True ((Get-FileHash $portableExe -Algorithm SHA256).Hash -eq $portableHash) "Portable installation altered during install!"
    Write-Host "  PASS: Existing config, backups, and portable installation preserved byte-for-byte."

    # =========================================================================
    # 2. Installed Application Startup & Native Architecture Verification
    # =========================================================================
    Write-Host "`n==> [Test 2] Launching installed RDPDeck.exe natively as standard user..."
    $launchInfo = [RdpDeckStdUserRunner]::LaunchAppAndVerifyNativeArch(
        (Join-Path $installDir "RDPDeck.exe"),
        $installDir,
        $expectedNativeMachine,
        3000)
    Write-Host "  PASS: Installed RDPDeck.exe launched cleanly as native $Rid ($launchInfo)."

    # =========================================================================
    # 3. Reinstall / Repair Behavior
    # =========================================================================
    Write-Host "`n==> [Test 3] Testing reinstall / repair as standard user..."
    $resReinstall = Invoke-MsiStdUser -Arguments "/i `"$MsiPath`" REINSTALL=ALL REINSTALLMODE=vomus" -LogName "02-reinstall.log"
    Assert-MsiExitZero -Result $resReinstall -Context "Reinstall failed"
    Verify-InstalledPayloadHashes -Manifest $manifest -InstalledRoot $installDir
    Assert-True ((Get-FileHash $seedConfigPath -Algorithm SHA256).Hash -eq $seedConfigHash) "config.json altered during reinstall!"
    Assert-True ((Get-FileHash $seedBackupPath -Algorithm SHA256).Hash -eq $seedBackupHash) "RDC backup altered during reinstall!"
    Write-Host "  PASS: Reinstall succeeded cleanly with all files and user data intact."

    # =========================================================================
    # 4. Major Upgrade Behavior (0.1.0 -> 0.1.1 using exact same reviewed payload)
    # =========================================================================
    Write-Host "`n==> [Test 4] Building synthetic 0.1.1 upgrade test MSI and testing MajorUpgrade..."
    $upgradeOutDir = Join-Path $testTemp "upgrade-msi"
    & (Join-Path $repoRoot "scripts\build-installer.ps1") `
        -Rid $Rid `
        -PayloadZip $ReviewedPayloadZip `
        -ExpectedZipSha256 $ExpectedZipSha256 `
        -Version "0.1.1" `
        -OutputDir $upgradeOutDir `
        -OutputFileName "RDPDeck-$Rid-0.1.1-test.msi"
    $upgradeMsi011 = Join-Path $upgradeOutDir "RDPDeck-$Rid-0.1.1-test.msi"

    $resUpgrade = Invoke-MsiStdUser -Arguments "/i `"$upgradeMsi011`"" -LogName "03-upgrade-0.1.1.log"
    Assert-MsiExitZero -Result $resUpgrade -Context "MajorUpgrade 0.1.0 -> 0.1.1 failed"
    $hkcuAfterUpgrade = @(Get-RdpDeckUninstallEntries $hkcuUninstallPath)
    Assert-True ($hkcuAfterUpgrade.Count -eq 1) "Expected 1 Installed Apps entry after upgrade, found $($hkcuAfterUpgrade.Count)"
    Assert-True ($hkcuAfterUpgrade[0].DisplayVersion -eq "0.1.1") "Expected DisplayVersion 0.1.1 after upgrade, got $($hkcuAfterUpgrade[0].DisplayVersion)"
    Verify-InstalledPayloadHashes -Manifest $manifest -InstalledRoot $installDir
    Assert-True ((Get-FileHash $seedConfigPath -Algorithm SHA256).Hash -eq $seedConfigHash) "config.json altered during upgrade!"
    Assert-True ((Get-FileHash $seedBackupPath -Algorithm SHA256).Hash -eq $seedBackupHash) "RDC backup altered during upgrade!"
    Assert-True ((Get-StartupRunValue) -eq "`"$portableExe`"") "Upgrade modified portable Run entry!"
    Write-Host "  PASS: MajorUpgrade 0.1.0 -> 0.1.1 verified (single ARP entry, preserved config/backups/portable)."

    # =========================================================================
    # 5. Uninstallation & Preservation of Config, Backups, and Portable Setup
    # =========================================================================
    Write-Host "`n==> [Test 5] Testing uninstallation and data/portable preservation..."
    $resUninst1 = Invoke-MsiStdUser -Arguments "/x `"$upgradeMsi011`"" -LogName "04-uninstall-default.log"
    Assert-MsiExitZero -Result $resUninst1 -Context "Uninstall failed"
    Assert-True (-not (Test-Path $installDir)) "Install folder was not removed on uninstall: $installDir"
    Assert-True (-not (Test-Path $startMenuLnk)) "Start Menu shortcut was not removed on uninstall."
    Assert-True (@(Get-RdpDeckUninstallEntries $hkcuUninstallPath).Count -eq 0) "Installed Apps entry remained after uninstall."
    Assert-True ((Get-FileHash $seedConfigPath -Algorithm SHA256).Hash -eq $seedConfigHash) "config.json was modified/deleted on uninstall!"
    Assert-True ((Get-FileHash $seedBackupPath -Algorithm SHA256).Hash -eq $seedBackupHash) "RDC backup was modified/deleted on uninstall!"
    Assert-True ((Get-FileHash $portableExe -Algorithm SHA256).Hash -eq $portableHash) "Portable binary was modified/deleted on uninstall!"
    Assert-True ((Get-StartupRunValue) -eq "`"$portableExe`"") "Portable HKCU\...\Run\RDPDeck entry was deleted on MSI uninstall!"
    Write-Host "  PASS: Clean uninstall verified; config, backups, portable folder, and portable startup preserved!"

    # =========================================================================
    # 6. Optional Desktop Shortcut + Optional Startup Registration + Upgrade + Cleanup
    # =========================================================================
    Write-Host "`n==> [Test 6] Testing optional Desktop shortcut & Windows sign-in startup + upgrade + cleanup..."
    Remove-ItemProperty -Path $runKeyPath -Name "RDPDeck" -ErrorAction SilentlyContinue

    $resOpt = Invoke-MsiStdUser -Arguments "/i `"$MsiPath`" INSTALL_DESKTOP_SHORTCUT=1 INSTALL_STARTUP=1" -LogName "05-install-options.log"
    Assert-MsiExitZero -Result $resOpt -Context "Optional features install failed"
    Assert-True (Test-Path $desktopLnk -PathType Leaf) "Optional Desktop shortcut not created."
    $dtSc = Get-ShortcutInfo $desktopLnk
    Assert-True ($dtSc.TargetPath -ieq (Join-Path $installDir "RDPDeck.exe")) "Desktop shortcut target mismatch: $($dtSc.TargetPath)"
    $expectedRun = "`"$(Join-Path $installDir 'RDPDeck.exe')`""
    Assert-True ((Get-StartupRunValue) -ieq $expectedRun) "Startup Run value mismatch: expected '$expectedRun', got '$(Get-StartupRunValue)'"
    Write-Host "  PASS: Desktop shortcut & HKCU\...\Run\RDPDeck verified."

    # Upgrade 0.1.0 -> 0.1.1 without passing option flags — must preserve both Desktop shortcut & Startup
    $resOptUpgrade = Invoke-MsiStdUser -Arguments "/i `"$upgradeMsi011`"" -LogName "06-upgrade-options.log"
    Assert-MsiExitZero -Result $resOptUpgrade -Context "Upgrade with options failed"
    Assert-True (Test-Path $desktopLnk -PathType Leaf) "Desktop shortcut was lost across upgrade!"
    Assert-True ((Get-StartupRunValue) -ieq $expectedRun) "Startup registration was lost across upgrade!"
    Write-Host "  PASS: Desktop shortcut & Startup registration preserved across MajorUpgrade."

    $resOptUninst = Invoke-MsiStdUser -Arguments "/x `"$upgradeMsi011`"" -LogName "07-uninstall-options.log"
    Assert-MsiExitZero -Result $resOptUninst -Context "Uninstall with options failed"
    Assert-True (-not (Test-Path $desktopLnk)) "Desktop shortcut was not removed on uninstall!"
    Assert-True (-not (Test-Path $startMenuLnk)) "Start Menu shortcut was not removed on uninstall!"
    Assert-True ($null -eq (Get-StartupRunValue)) "Installer-owned HKCU\...\Run\RDPDeck was not removed on uninstall!"
    Write-Host "  PASS: Desktop shortcut, Start Menu shortcut, and installer-owned startup removed cleanly on uninstall."

    # =========================================================================
    # 7. App-Enabled Startup Registration Cleanup on Uninstall
    # =========================================================================
    Write-Host "`n==> [Test 7] Testing cleanup of app-enabled startup registration on uninstall..."
    $resAppStartInst = Invoke-MsiStdUser -Arguments "/i `"$MsiPath`"" -LogName "08-install-app-startup.log"
    Assert-MsiExitZero -Result $resAppStartInst -Context "Install for app-startup test failed"
    Assert-True ($null -eq (Get-StartupRunValue)) "Startup should be absent after default install."
    # Simulate user toggling 'Launch at Windows sign-in' inside RDPDeck Settings
    Set-ItemProperty -Path $runKeyPath -Name "RDPDeck" -Value $expectedRun -Type String
    Assert-True ((Get-StartupRunValue) -ieq $expectedRun) "Could not seed simulated app-enabled Run value."

    $resAppStartUninst = Invoke-MsiStdUser -Arguments "/x `"$MsiPath`"" -LogName "09-uninstall-app-startup.log"
    Assert-MsiExitZero -Result $resAppStartUninst -Context "Uninstall for app-startup test failed"
    Assert-True ($null -eq (Get-StartupRunValue)) "App-enabled HKCU\...\Run\RDPDeck pointing to uninstalled exe was NOT cleaned up!"
    Write-Host "  PASS: Applicable app-enabled startup registration cleaned up on uninstall."

    # =========================================================================
    # 8. Wrong-Architecture Installation Refusal
    # =========================================================================
    Write-Host "`n==> [Test 8] Testing wrong-architecture MSI refusal ($WrongArchMsiPath on $Rid)..."
    $resWrong = Invoke-MsiStdUser -Arguments "/i `"$WrongArchMsiPath`"" -LogName "10-wrong-arch.log"
    Assert-True ($resWrong.ExitCode -ne 0) "SECURITY FAILURE: Wrong-architecture MSI succeeded on $Rid (exit code 0)!"
    Assert-True (-not (Test-Path $installDir)) "Wrong-architecture MSI created install directory!"
    Assert-True (@(Get-RdpDeckUninstallEntries $hkcuUninstallPath).Count -eq 0) "Wrong-architecture MSI created Installed Apps entry!"
    if ($Rid -eq "win-arm64") {
        $wrongLog = Get-Content -Path $resWrong.LogPath -Raw -ErrorAction SilentlyContinue
        Assert-True ($wrongLog -match "cannot be installed on this processor architecture") "Expected native host architecture LaunchCondition refusal in ARM64 log!"
        Write-Host "  PASS: x64 MSI explicitly refused on native Windows ARM64 (exit code $($resWrong.ExitCode), LaunchCondition verified)."
    }
    else {
        Write-Host "  PASS: ARM64 MSI refused natively on Windows x64 (exit code $($resWrong.ExitCode))."
    }

    # =========================================================================
    # 9. Post-Test Registry, Service, and Scheduled Task Integrity Audit
    # =========================================================================
    Write-Host "`n==> [Test 9] Auditing Windows RDC history, Services, Scheduled Tasks, and HKLM..."
    $rdcAfter = Get-RegistryTreeSnapshot $rdcRegPath
    Assert-True ($rdcAfter -eq $backupRdcBefore) "HKCU\Software\Microsoft\Terminal Server Client changed during MSI lifecycle!"

    $servicesAfter = @(Get-Service | Select-Object -ExpandProperty Name | Sort-Object) -join ","
    Assert-True ($servicesAfter -eq $servicesBefore) "Unexpected Windows Service changes detected!"
    $rdpDeckServices = @(Get-Service | Where-Object { $_.Name -match 'RDPDeck' -or $_.DisplayName -match 'RDPDeck' })
    Assert-True ($rdpDeckServices.Count -eq 0) "Unexpected RDPDeck Windows Service registered!"

    $rdpDeckTasks = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match 'RDPDeck' -or $_.TaskPath -match 'RDPDeck' })
    Assert-True ($rdpDeckTasks.Count -eq 0) "Unexpected RDPDeck Scheduled Task registered!"

    Assert-True (@(Get-RdpDeckUninstallEntries $hklmUninstallPath).Count -eq $hklmUninstallBefore) "Unexpected HKLM Uninstall entry detected!"
    Assert-True (-not (Test-Path "HKCU:\Software\RDPDeck\Installer")) "Installer metadata registry key was not cleaned up on uninstall!"
    Write-Host "  PASS: Zero unexpected changes to RDC history, Services, Scheduled Tasks, HKLM, or leftover installer keys."

    Write-Host "`n=== ALL 9 INSTALLER VERIFICATION SUITES PASSED ON $Rid ==="
}
finally {
    # Restore runner state cleanly
    if ($null -eq $startupBefore) {
        Remove-ItemProperty -Path $runKeyPath -Name "RDPDeck" -ErrorAction SilentlyContinue
    }
    else {
        Set-ItemProperty -Path $runKeyPath -Name "RDPDeck" -Value $startupBefore -Type String -ErrorAction SilentlyContinue
    }
    if (-not $configPreexisted -and (Test-Path $userDataDir)) {
        Remove-Item -Path $userDataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $testTemp) {
        Remove-Item -Path $testTemp -Recurse -Force -ErrorAction SilentlyContinue
    }
}
