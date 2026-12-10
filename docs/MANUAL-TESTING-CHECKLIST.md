# Manual Validation Checklist (Windows 11 x64 & ARM64)

Automated unit tests (`RDPDeck.Core.Tests`) verify core logic on Linux and Windows, and automated Windows integration/smoke tests (`RDPDeck.Windows.Tests`) run in Windows CI. Because interactive GUI rendering, visual layout, DWM styling, live `mstsc.exe` handoff, and physical ARM64 desktop behavior cannot be fully verified headless, execute this checklist on physical **Windows 11 x64** and **Windows 11 ARM64** systems before publishing a release.

## 1. Native Architecture Verification

- [ ] **Windows 11 ARM64:** Extract `RDPDeck-win-arm64-self-contained.zip` (and `RDPDeck-win-arm64.zip` on a machine with the .NET 10 ARM64 Desktop Runtime) and launch `RDPDeck.exe`.
- [ ] Open **Task Manager → Details**, enable the **Architecture** column, and confirm `RDPDeck.exe` runs as **ARM64** (not `x64` or `x86`).
- [ ] **Windows 11 x64:** Extract `RDPDeck-win-x64-self-contained.zip` (and `RDPDeck-win-x64.zip`) and confirm `RDPDeck.exe` runs as **x64** in Task Manager.
- [ ] Confirm launching `RDPDeck.exe` does **not** spawn an extra console window and does **not** trigger a UAC administrator elevation prompt.

## 2. First-Run Automatic Discovery & Registry Integrity

- [ ] On a user account with existing Remote Desktop Connection history (`mstsc.exe` previously used), open `RDPDeck.exe` with no prior `%LOCALAPPDATA%\RDPDeck\config.json`.
- [ ] Confirm existing MRU and `Servers` connections appear immediately as tiles without any setup wizard.
- [ ] Confirm non-default ports display a `:port` badge and default port `3389` does not clutter the tile.
- [ ] Confirm `UsernameHint` from `HKCU\Software\Microsoft\Terminal Server Client\Servers\<host>` appears where available.
- [ ] Open `regedit.exe` and verify `HKCU\Software\Microsoft\Terminal Server Client\Default` and `...\Servers` were **not modified**.

## 3. Native `mstsc.exe` Launching & Saved Credentials

- [ ] Click an ordinary discovered tile and verify Microsoft's native Remote Desktop Connection window opens immediately targeting the exact host/port.
- [ ] Verify no temporary `.rdp` file was created in `%LOCALAPPDATA%\RDPDeck\launch\` for ordinary connections.
- [ ] Verify native RDC reuses any Windows Credential Manager saved credentials for that host and displays normal certificate/credential prompts when applicable.
- [ ] Launch two different connections simultaneously and verify multiple concurrent `mstsc.exe` windows work smoothly.
- [ ] Verify the RDPDeck status banner reports *Launched Remote Desktop Connection for ...* and never claims the remote session connected.
- [ ] Enable **Minimize after launching a connection** in Settings, launch a tile, and verify RDPDeck minimizes.
- [ ] **Client-side credential prompting (Linux `xrdp` / non-NLA host):** Verify the checkbox under **Add/Edit Connection → Optional Native RDC Settings** defaults unchecked; enable it for a non-NLA server without saved credentials and verify native `mstsc.exe` presents the Windows credential dialog with **Remember me**, and subsequent launches reuse those Windows-saved credentials automatically. Verify directly associated `.rdp` files disable the checkbox and remain unmodified.

## 4. UI, Themes, High-DPI & Accessibility

- [ ] Switch themes in Settings across **Light**, **Dark**, and **Windows System**; verify cards, text contrast, borders, dialogs, and the Windows 11 title bar update cleanly.
- [ ] While set to **Windows System**, toggle Windows 11 **Settings → Personalization → Colors** between Light and Dark and verify RDPDeck updates live.
- [ ] Test at **100%**, **150%**, and **200%** display scaling (and across multi-monitor mixed DPI) to verify crisp typography and vector icons.
- [ ] Resize the window down to minimum dimensions (`680×460`) and maximize it; close and reopen RDPDeck to verify window bounds are remembered.
- [ ] Switch between **Grid** (Small / Medium / Large tiles) and **Compact List** views.
- [ ] Test full keyboard navigation: `Ctrl+F` (search), `Esc` (clear search), `Ctrl+N` (add connection), `F5` (refresh), `Ctrl+,` (settings), `Tab` across tiles, `Enter` to launch, and verify visible focus rings.
- [ ] Verify screen-reader accessibility using Windows **Narrator** on search box, tiles, favorite toggle, and dialogs.

## 5. Connection, Group, Hidden & `.rdp` Management

- [ ] Manually add IPv4, IPv6 (`[2001:db8::10]:3390`), hostname, and FQDN connections; verify invalid/injection inputs show clear validation errors.
- [ ] Edit friendly name, description, username hint, group, favorite star, built-in icon, and custom PNG/ICO icon; click **Refresh** (`F5`) and verify custom metadata is preserved.
- [ ] Right-click a tile and verify all context menu actions: **Connect**, **Edit...**, **Add/Remove Favorite**, **Move to Group**, **Move Up / Down**, **Duplicate Connection**, **Copy Endpoint**, **Hide from RDPDeck**, **Delete from RDPDeck**, and **Remove from Windows RDC History...**.
- [ ] Verify **Remove from Windows RDC History...** is **enabled** only when matching MRU entries exist in `HKCU\Software\Microsoft\Terminal Server Client\Default`, and **disabled** for manual-only connections with no matching MRU entry.
- [ ] Hide a discovered connection via **Hide from RDPDeck**, click **Refresh** (`F5`), verify it does not reappear and Windows RDC registry history is unchanged, then restore it from **Hidden / Excluded**.
- [ ] Delete a discovered connection via **Delete from RDPDeck**, click **Refresh** (`F5`) and restart RDPDeck, verify it does **not** reappear and Windows RDC history is unchanged, then restore it independently via **Hidden & Deleted Connections** (also accessible in Settings).
- [ ] Create a second manual profile targeting the same endpoint as a discovered connection, then use **Remove from Windows RDC History...** on the discovered connection:
  - [ ] Confirm the dialog displays the connection's friendly name, exact authoritative effective endpoint, matching MRU entry count (when > 1), explains clearly that **only Windows RDC MRU history** will be modified (preserving RDPDeck tiles, saved credentials, username hints, cached certificates, and `Default.rdp`, and noting that the last-used address may remain in the native RDC Computer field until another connection is made), and has **Cancel** focused as the default button.
  - [ ] Open `mstsc.exe` and re-open the confirmation dialog; verify the **Remove** button is **disabled** with the blocking notice instructing you to close Remote Desktop Connection, and confirm `mstsc.exe` is **never terminated**.
  - [ ] Close `mstsc.exe`, confirm **Remove**, and verify via `regedit.exe` that:
    - Only matching `MRU*` values under `HKCU\Software\Microsoft\Terminal Server Client\Default` were deleted atomically.
    - Unrelated `MRU*` values were preserved at their original indices (not renumbered) and the `Default` key was not deleted.
    - `HKCU\Software\Microsoft\Terminal Server Client\Servers` (including `UsernameHint` and `CertHash`) was **not modified**.
    - Both the discovered tile and the separate manual profile in RDPDeck remained intact (Windows RDC history removal does not delete or exclude RDPDeck profiles).
    - A local backup JSON containing only affected MRU value names, types, endpoint values, and deletion timestamp was created in `%LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\` and loads cleanly in Settings.
  - [ ] Afterward, independently select **Delete from RDPDeck** on the discovered tile and verify it removes only that tile, persists the local exclusion across Refresh/restart, leaves the separate manual profile intact, and does **not** touch the Windows Registry.
- [ ] Verify **Settings → Restore Windows RDC History...** refuses to run while `mstsc.exe` is open, restores only backed-up Windows MRU entries cleanly once closed without modifying RDPDeck local profiles, does **not** overwrite unrelated string, `REG_DWORD`, `REG_BINARY`, `REG_MULTI_SZ`, empty, or whitespace MRU slots, and clearly reports any conflicts.
- [ ] Simulate a local save failure (e.g., temporarily lock `%LOCALAPPDATA%\RDPDeck\config.json` or mark read-only) while editing settings or deleting a local connection; verify RDPDeck displays an **Error** banner (never a misleading success message), offers **Retry Save**, and succeeds once unlocked. Separately verify that **Remove from Windows RDC History...** still operates independently without touching `config.json`.
- [ ] Verify exported portable JSON configuration does **not** include local RDC history backup files or local `.rdp` file paths/hashes.
- [ ] Create, rename, reorder, and delete a group; verify deleting a group moves its connections to Ungrouped rather than deleting them.
- [ ] Import an `.rdp` file containing explicit `screen mode id:i:1` (windowed), `use multimon:i:0` (single monitor), and test security-sensitive entries (`password 51`, `authentication level:i:0`, `alternate shell`) and verify the review dialog explicitly reports both explicit false display flags, stripped credentials, blocked settings, and native-default unsupported keys.
- [ ] Associate an existing `.rdp` file directly in **Edit Connection**, verify the full-trust delegation notice and internal `full address` inspection appear, modify the `.rdp` file on disk, click the tile, and verify RDPDeck warns and prompts for confirmation before launching `mstsc.exe`. Then replace the file with an oversized (> 256 KB) or unreadable file and confirm RDPDeck refuses launch with a clear error.
- [ ] Configure optional RDC settings (Full-screen, explicit Windowed, Multi-monitor, explicit Single monitor, custom resolution, `/admin`, RD Gateway) on a connection and confirm `mstsc.exe` launches with the expected options.
- [ ] Inspect both self-contained ZIPs (`RDPDeck-win-x64-self-contained.zip` and `RDPDeck-win-arm64-self-contained.zip`) and confirm `LICENSE`, `THIRD-PARTY-NOTICES.md`, and `licenses/dotnet-runtime-LICENSE.TXT`, `licenses/dotnet-runtime-THIRD-PARTY-NOTICES.TXT`, and `licenses/windowsdesktop-LICENSE.TXT` are present and match the redistributed .NET runtime version.

## 6. Configuration Portability & Optional Desktop Features

- [ ] Export configuration (`rdpdeck-config.json`) on Windows x64, inspect the JSON to confirm zero passwords or absolute local paths, copy it to Windows ARM64 (or vice versa), and verify both **Import & Merge** and **Import & Replace** (with confirmation prompt) preserve custom icons and connections.
- [ ] Test **Restore Default Settings** and confirm preferences reset while connections and groups remain intact.
- [ ] Corrupt `%LOCALAPPDATA%\RDPDeck\config.json` manually (invalid JSON), reopen RDPDeck, and verify a timestamped `.corrupt.*.json` backup is created and a warning banner is displayed.
- [ ] Enable **Minimize to Windows system tray**, minimize the window, verify tray icon left-click restores the window and right-click menu offers **Open RDPDeck** and **Exit**.
- [ ] Verify **Launch at Windows sign-in** is disabled by default; toggle it on, verify `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\RDPDeck` points to the quoted `RDPDeck.exe`, then toggle it off and confirm the registry value is deleted.

## 7. Offline / Network Boundary Verification

- [ ] Run RDPDeck with network monitoring (e.g., Resource Monitor → Network or Sysinternals ProcMon) while browsing, searching, refreshing RDC history, importing/exporting local configs, and editing connections; verify `RDPDeck.exe` generates **zero** autonomous outbound or listening network activity.
- [ ] Separately test selecting an `.rdp` or JSON file on a UNC network share (`\\server\share\...`) and confirm any SMB file-share activity is attributable solely to the user-selected UNC path.

---

## 10. Windows MSI Installer Interactive Validation (Physical Windows 11 x64 & ARM64)

Automated CI executes silent (`/qn`) standard-user install, native app launch, repair, `0.1.0 → 0.1.1` MajorUpgrade, startup-ownership transitions, wrong-architecture refusal, invalid-path refusal, and uninstall on `windows-latest` (Windows Server 2025 x64, with ephemeral `DisableMSI=0` to match Windows 11 Client default) and `windows-11-arm` (native Windows 11 ARM64, zero policy adjustment). Perform the following interactive checks on physical Windows 11 x64 and ARM64 devices:

- [ ] **No UAC prompt (standard user account):** Double-click `RDPDeck-win-x64.msi` (on Windows 11 x64) and `RDPDeck-win-arm64.msi` (on Windows 11 ARM64) as a non-administrator standard user; confirm no UAC elevation prompt appears.
- [ ] **Interactive wizard UI:** Step through Welcome → License Agreement (verify MIT License and runtime notice text render legibly in the scrollable RTF box and Next stays disabled until accepted) → Install Directory & Options (verify default `%LOCALAPPDATA%\Programs\RDPDeck\`, Browse dialog works, both Desktop shortcut and Sign-in startup checkboxes are unchecked by default, and the data-preservation notice is legible) → Verify Ready → Progress → Exit Dialog.
- [ ] **Optional launch after installation:** Leave **Launch RDPDeck** checked on the Exit dialog, click **Finish**, and confirm RDPDeck opens normally (verify in Task Manager Details → Architecture that it runs as `ARM64` on ARM64 and `x64` on x64).
- [ ] **Portable startup coexistence in UI:** With an existing portable copy's `HKCU\...\Run\RDPDeck` entry present, open the installer wizard and confirm the Sign-in startup checkbox is disabled with the portable-copy preservation notice visible.
- [ ] **Windows Installed Apps UI:** Open **Windows Settings → Apps → Installed apps**, confirm **RDPDeck** appears with version `0.1.0`, publisher `RDPDeck Contributors`, and the RDPDeck icon, and test uninstalling directly from Installed apps.
- [ ] **Interactive wrong-architecture dialog (ARM64):** Double-click `RDPDeck-win-x64.msi` on a physical Windows 11 ARM64 PC and confirm the installer refuses immediately with a clear processor-architecture error dialog before writing any files.
- [ ] **Invalid path dialog (without `uica.dll`):** Enter a non-existent drive (`Q:\BadPath`) or UNC path (`\\server\share\RDPDeck`) in the folder field and click **Next**; confirm Windows Installer displays an error dialog and prevents proceeding.
- [ ] **Physical in-place same-version MSI upgrade (`v0.1.0` → updated `v0.1.0`):** On a Windows 11 machine with the earlier `v0.1.0` MSI already installed (with existing connections, preferences, shortcuts, and/or startup registration), double-click the updated `v0.1.0` MSI without uninstalling first; confirm it upgrades cleanly in place, preserves all user data/preferences/shortcuts/startup registration, shows only one **RDPDeck** entry in **Installed apps**, exposes **Client-side credential prompting**, and can be repaired and uninstalled cleanly afterward. Also test starting the upgrade while `RDPDeck.exe` is running to verify the Windows Installer Files-in-Use / Restart Manager prompt closes and replaces files cleanly.

