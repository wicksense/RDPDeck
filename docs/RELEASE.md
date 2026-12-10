# RDPDeck Release & Installer Packaging Guide

This document describes RDPDeck's distribution packages, installer architecture, binary provenance for `v0.1.0`, and checksum verification procedure.

## Release Package Matrix (`v0.1.0`)

Each release provides **six** offline Windows 11 distribution packages across two native architectures (`win-x64` and `win-arm64`):

| File | Architecture | Format | Bundled .NET 10 Runtime | Elevation Required |
| :--- | :--- | :--- | :---: | :---: |
| `RDPDeck-win-x64.msi` | Windows 11 x64 | Per-user MSI installer | Yes | No |
| `RDPDeck-win-arm64.msi` | Windows 11 ARM64 (native) | Per-user MSI installer | Yes | No |
| `RDPDeck-win-x64-self-contained.zip` | Windows 11 x64 | Portable ZIP | Yes | No |
| `RDPDeck-win-arm64-self-contained.zip` | Windows 11 ARM64 (native) | Portable ZIP | Yes | No |
| `RDPDeck-win-x64.zip` | Windows 11 x64 | Portable ZIP | No (framework-dependent) | No |
| `RDPDeck-win-arm64.zip` | Windows 11 ARM64 (native) | Portable ZIP | No (framework-dependent) | No |

All self-contained ZIP and MSI packages bundle the application `LICENSE`, `THIRD-PARTY-NOTICES.md`, and the exact .NET 10 runtime and Windows Desktop runtime `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT` files under `licenses/`.

## Installer vs. Portable ZIP

- **Use the MSI installer** when you want standard Windows 11 integration: Start Menu shortcut, optional Desktop shortcut, optional current-user sign-in startup, **Windows Settings → Apps → Installed apps** registration, and seamless in-place upgrades (`UpgradeCode: {E3F84C6A-7B21-4D8F-9C42-6E5A8B1F3D90}`).
- **Use a portable ZIP** when you want zero installation (for example, running from a custom folder, synced tools directory, or removable drive, or keeping multiple side-by-side copies).
- **Coexistence:** Both formats read and write user configuration in `%LOCALAPPDATA%\RDPDeck\` and can coexist safely. Installing, repairing, upgrading, or uninstalling an MSI never modifies or deletes `%LOCALAPPDATA%\RDPDeck\config.json`, `%LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\`, or any existing portable folder.

## Binary Provenance (`v0.1.0` MSI Packages)

The `v0.1.0` MSI installers (`RDPDeck-win-x64.msi` and `RDPDeck-win-arm64.msi`) package the **exact, unmodified** self-contained application binaries produced at commit `59034b6ae0a997e4f3a72e970f3ccbd75a7b724e` (CI run `48484473198`), which includes the client-side credential prompting setting and updated RDC history deletion confirmation text:

- **x64 source artifact:** `16371723821` — `RDPDeck-win-x64-self-contained.zip` (SHA-256 `5e5e76d140777661429f4dad73ae1636ed69ec75870564a8ac8d3a249c8e3d57`)
- **ARM64 source artifact:** `16372056490` — `RDPDeck-win-arm64-self-contained.zip` (SHA-256 `184273df2d9cee4f6f0cf748f3e9fd5e78937d2992068c361768c850b6f45a62`)

`scripts/build-installer.ps1` verifies the exact input ZIP SHA-256 and PE architectures before harvesting the payload, and `scripts/test-installer.ps1` verifies every installed file's SHA-256 hash verbatim against the source ZIP manifest on both `windows-latest` (x64) and `windows-11-arm` (native ARM64), including a real same-version in-place upgrade from the earlier verified `v0.1.0` MSI (`48454871844`, artifact `16358078928`) via `<MajorUpgrade Schedule="afterInstallInitialize" AllowSameVersionUpgrades="yes" />`. Application source under `src/` is isolated from `installer/` and is not rebuilt when packaging `v0.1.0` MSIs.

## Installer Architecture & Security Properties

- **Toolchain & Licensing:** Built with **WiX Toolset v5.0.2** (`WixToolset.Sdk/5.0.2` and `WixToolset.UI.wixext/5.0.2`), pinned in `installer/Directory.Packages.props` and `installer/RDPDeck.Installer.wixproj`. WiX v5.0.2 is the final pure **MS-RL** open-source WiX release (prior to WiX v6/v7's Open Source Maintenance Fee binary EULA) and provides native Windows ARM64 and x64 MSI tooling.
- **Strictly Per-User, Non-Elevated:**
  - `Scope="perUser"`, `ALLUSERS` omitted, `SummaryInformation WordCount` bit 8 (`NoElevation`) set, and zero `HKLM` rows in the MSI `Registry` table.
  - Default install path: `%LOCALAPPDATA%\Programs\RDPDeck\`.
  - No Windows Services, no Scheduled Tasks, no privileged helpers, no auto-updaters, and no telemetry or network requests.
  - Never modifies `HKCU\Software\Microsoft\Terminal Server Client`, Windows Credential Manager, cached certificates, or RDC policies.
- **Native Architecture Enforcement:**
  - `RDPDeck-win-x64.msi` (`Template = x64;1033`) and `RDPDeck-win-arm64.msi` (`Template = Arm64;1033`) each query `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment\PROCESSOR_ARCHITECTURE` via standard MSI `RegistrySearch` (`AppSearch`) and enforce `<Launch Condition="Installed OR (NATIVE_HOST_ARCH = ...)" />`.
  - Prevents accidental x64 MSI installation under x64 emulation on Windows 11 ARM64 as well as ARM64 installation on x64, with zero custom-action DLLs.
- **Zero Custom-Action DLLs or Scripts:**
  - `Binary` table contains only the 6 standard WiX UI bitmap/icon assets (`WixUI_Bmp_*`, `WixUI_Ico_*`); `uica.dll` is intentionally omitted via `CustomLicenseDlg.wxs` and `CustomInstallDirDlg.wxs`.
  - Invalid/unsupported installation paths (non-existent drives, UNC network paths, invalid filename characters, and unwritable system directories like `C:\Program Files`) are rejected natively by Windows Installer (`SetTargetPath` / `CostFinalize` / NTFS ACLs with clean rollback). Note: because `uica.dll`'s `WixUIValidatePath` is omitted, Windows Installer does not block a user from explicitly choosing a writable mapped network drive letter or `SUBST` drive.
  - Optional post-install launch uses standard MSI Type 18 (`FileRef="RDPDeckExe"`, `Return="asyncNoWait"`).
- **Startup Registration Ownership:**
  - Disabled by default (`INSTALL_STARTUP` empty).
  - Never silently overwrites an existing `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\RDPDeck` entry owned by another (portable) copy — both in the UI (checkbox disabled with notice) and in silent `/qn` installs.
  - `StartupRegistrationComponent` is `Permanent="yes" Transitive="yes"`, preventing MSI's `RemoveRegistryValues` from blindly deleting a portable copy's `Run\RDPDeck` value during uninstall, repair, or `MajorUpgrade`.
  - Upgrades and repairs inspect the live `HKCU\...\Run\RDPDeck` value against the previously installed executable path rather than relying on stale metadata — preserving user changes made inside RDPDeck Settings.
  - On real uninstallation (`REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE`), a narrowly scoped deferred `[System64Folder]reg.exe` action (`Impersonate="yes"`, `Return="ignore"`, static command line with zero dynamic interpolation) removes `HKCU\...\Run\RDPDeck` **only** when its value matches `"[INSTALLFOLDER]RDPDeck.exe"`.
  - *Documented limitations of the `reg.exe` cleanup action:* (1) a brief ~1–3s TOCTOU window exists between `AppSearch` reading `EXISTING_STARTUP_VALUE` and deferred execution if an external process concurrently modifies `Run\RDPDeck` mid-uninstall; (2) if an enterprise Group Policy sets `DisableRegistryTools=1`, `reg.exe` is blocked and `Return="ignore"` allows uninstall to finish without removing `Run\RDPDeck`.

## Verifying Package Checksums

Download `SHA256SUMS-installers.txt` (for MSI installers) or `SHA256SUMS.txt` (for portable ZIPs) alongside the release packages and verify on Windows PowerShell:

```powershell
Get-FileHash .\RDPDeck-win-x64.msi, .\RDPDeck-win-arm64.msi -Algorithm SHA256
```

Compare each output hash against the corresponding line in `SHA256SUMS-installers.txt`.
