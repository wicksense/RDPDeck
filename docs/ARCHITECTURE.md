# RDPDeck Architecture

RDPDeck is organized into three production projects, two automated test projects, and one isolated development-only screenshot utility, maintaining a clean boundary between platform-independent core logic, Windows OS integration, and the WPF presentation layer.

## Project Structure

```text
RDPDeck/
├── src/
│   ├── RDPDeck.Core/            # Target: net10.0 (zero external dependencies)
│   ├── RDPDeck.Windows/         # Target: net10.0-windows (zero external dependencies)
│   └── RDPDeck/                 # Target: net10.0-windows, WPF WinExe (zero external dependencies)
├── tests/
│   ├── RDPDeck.Core.Tests/      # Target: net10.0 (runs on Linux, Windows x64, Windows ARM64)
│   └── RDPDeck.Windows.Tests/   # Target: net10.0-windows (runs on Windows x64 and ARM64)
├── tools/
│   └── RDPDeck.ScreenshotGenerator/ # Dev-only synthetic WPF screenshot harness (not packaged)
├── scripts/                     # Packaging, runtime license bundling, & PE architecture verification
├── docs/                        # Architecture, security, screenshots, and manual testing checklist
└── .github/workflows/           # Multi-architecture CI (ubuntu-latest, windows-latest, windows-11-arm)
```

## Layer Responsibilities

### 1. `RDPDeck.Core` (`net10.0`)

Contains all domain models, validation, parsing, storage, and query logic with no Windows API dependencies so core business rules and security invariants run natively in tests on Linux and Windows:

- **`Models/ConnectionModels.cs`**: Data contracts for `ConnectionProfile` (with authoritative `EffectiveEndpoint`), `RdpConnectionOptions` (including `PromptForCredentialsOnClient` and `AssociatedRdpFileSha256`), `ConnectionGroup`, `CustomIconAsset`, `AppPreferences`, and versioned `RdpDeckConfig`.
- **`Validation/EndpointParser.cs`**: Strict untrusted-input parser for IPv4, IPv6 (bracketed/unbracketed), ASCII hostnames/FQDNs, ports (rejecting contradictory embedded vs. explicit ports), RD Gateways, username hints, `.rdp` file paths, resolutions, and custom icon image signatures + header pixel dimensions (PNG, BMP, and ICO including PNG frames and inner DIB `BITMAPINFOHEADER`/`BITMAPCOREHEADER` dimensions, XOR payload size, and directory-to-payload consistency). Performs zero DNS lookups.
- **`Storage/BoundedFileReader.cs`**: Single-handle bounded file reader preventing `FileInfo.Length` TOCTOU races and unbounded memory allocations across config, import, backup, `.rdp`, and icon reads.
- **`Storage/ConfigValidator.cs`**: Authoritative object-graph validator shared by local config loading, saving, merging, and portable imports (unique connection/group/icon IDs, null-element rejection, contradictory endpoint/host/port rejection, authoritative discovery/exclusion key consistency, enum validation, and collection bounds).
- **`Storage/ConfigStore.cs`, `ConfigPortabilityService.cs`, & `LegacyPendingExclusionInspector.cs`**: Atomic JSON persistence with pre-save full-graph & 5 MiB serialized-size validation (`ValidateAndSerializeForSave` / `TrySave`), collision-free corruption preservation, clone-validate-before-commit portable merge/replace, and strictly read-only preservation/notification for any legacy `pending-exclusions.json` left by earlier development builds (never auto-replayed or deleted).
- **`Discovery/RdcDiscoveryService.cs`**: Defines `IRdcRegistryReader` and implements deduplication, metadata-preserving merging, authoritative parsed-endpoint key normalization, collection-limit enforcement, and persistent local exclusion enforcement (`DeletedDiscoveredExclusions`) across `Default` MRU and `Servers` history.
- **`History/RdcHistoryModels.cs`, `RdcMruMatcher.cs`, `RdcHistoryBackupStore.cs`, & `RdcHistoryManager.cs`**: Defines `IRdcMruRegistryStore`, `ITransactionalRdcMruRegistryStore`, `IRdcProcessInspector`, strict complete-endpoint matching, symmetric restorable backup validation (`RdcHistoryBackupValidator` + post-write round-trip check), fail-closed transactional mutation orchestration (catching missing native API exceptions cleanly and re-checking live MRU slots before reporting `NothingToDelete`), `mstsc.exe` process blocking, and discriminated slot occupancy protection. Operates completely independently of RDPDeck local configuration.
- **`RdpFiles/RdpFileParser.cs`**: Safely decodes UTF-8/UTF-16 `.rdp` files, extracts supported settings (including explicit `false` display flags), strips credentials/binary blobs, blocks security-weakening directives, reports unsupported keys transparently, and provides `InspectAssociatedFile` (effective address, SHA-256 digest, UNC flag, unsanitized directive summary) for direct `.rdp` associations.
- **`Launching/MstscLaunchPlanBuilder.cs`**: Defines `IRdpLauncher` and builds argument lists (`MstscLaunchPlan`). Uses direct `/v:<target>` launches for ordinary connections; generates a minimal sanitized `.rdp` file only when RD Gateway, explicit username override, explicitly disabled `FullScreen == false` / `UseAllMonitors == false`, or per-connection `PromptForCredentialsOnClient` requires one; flags direct `.rdp` file associations explicitly without overriding them.
- **`Query/ConnectionQueryService.cs` & `Services/ConnectionManager.cs`**: Search, sorting, section grouping, unique-ID generation, and profile-reference-bound connection/group mutations.

### 2. `RDPDeck.Windows` (`net10.0-windows`)

Encapsulates Windows-specific OS integration behind thin, testable adapters:

- **`Registry/WindowsRdcRegistryReader.cs`**: Strictly read-only `IRdcRegistryReader` using `HKCU\Software\Microsoft\Terminal Server Client\{Default,Servers}` (accepts an isolated synthetic base path for automated tests).
- **`Registry/WindowsTransactionalRegistry.cs`**: Thin Win32 P/Invoke wrapper around `ktmw32.dll` (`CreateTransaction`, `CommitTransaction`, `RollbackTransaction`) and `advapi32.dll` (`RegOpenKeyTransactedW`, `RegCreateKeyTransactedW`) using `SafeHandle` types valid on both x64 and ARM64, failing closed cleanly on missing DLLs, missing entry points, or unsupported platforms.
- **`Registry/WindowsRdcMruRegistryStore.cs`**: Implements `IRdcMruRegistryStore` and `ITransactionalRdcMruRegistryStore` restricted exclusively to individual validated `MRU<digits>` values under `HKCU\Software\Microsoft\Terminal Server Client\Default`. Uses a per-session cross-process named `Mutex`, Enlist-First TxR exact-backup comparison (requiring exact value name, exact ordinal raw string, and exact value kind on delete; genuine `Absent` slot on restore), and discriminated `ProbeMruSlot` occupancy classification. Never touches `Servers`, never deletes keys, never renumbers remaining MRU values.
- **`Integration/WindowsRdcProcessInspector.cs`**: Read-only `IRdcProcessInspector` detecting whether `mstsc.exe` is currently running so RDPDeck refuses registry edits while RDC is active (never terminates RDC processes).
- **`Launching/WindowsMstscLauncher.cs` & `WindowsMstscLocator.cs`**: Resolves `mstsc.exe` strictly within `%SystemRoot%\System32`, writes temporary `.rdp` launch files exclusively (`FileMode.CreateNew`) with full random GUID filenames, cleans up immediately on failed launch and prunes stale files at startup, and invokes `Process.Start` with `UseShellExecute = false` and `ArgumentList`.
- **`Integration/WindowsThemeHelper.cs`**: Reads `AppsUseLightTheme` (read-only) and applies Windows 11 DWM immersive dark title bar and rounded window corners (`dwmapi.dll`).
- **`Integration/WindowsStartupManager.cs`**: Opt-in per-user startup registration under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
- **`Integration/WindowsTrayIcon.cs`**: Pure Win32 `Shell_NotifyIconW` system tray icon with native popup menu (pointer-sized `nuint` P/Invoke signatures verified for native x64 and ARM64, zero WinForms dependencies).

### 3. `RDPDeck` (`net10.0-windows`, WPF)

Lightweight MVVM desktop shell built purely on .NET 10 WPF:

- **`ViewModels/`**: `ObservableObject`, `RelayCommand`, `ConnectionTileViewModel`, `ConnectionSectionViewModel`, and `MainViewModel` (completely independent Windows RDC history vs. local config operations, read-only legacy `pending-exclusions.json` notice, explicit save error propagation, `RetrySaveCommand`, profile-bound confirmation targets, and fail-closed pre-launch direct `.rdp` inspection hook).
- **`Services/`**: `ThemeManager` (coordinates .NET 10 `Application.ThemeMode`, semantic `LightTheme.xaml`/`DarkTheme.xaml` dictionaries, DWM chrome, and live OS theme updates) and `IconHelper` (24×24 built-in vector paths + validated dual-dimension-bounded custom icon decoding).
- **`Views/` & `MainWindow.xaml`**: Main tile/list dashboard plus focused modal dialogs for connection editing (with 3-state display/multi-monitor selectors and direct `.rdp` trust disclosure), group management, hidden & deleted excluded connections, `.rdp` import review, Windows RDC history removal confirmation (blocking removal when `mstsc.exe` is open), Windows RDC history backup restoration, and settings/portability.

## Launch Data Flow

```text
User clicks tile
  -> MainViewModel.LaunchConnection(tile)
    -> [If direct .rdp file associated: inspect full address, SHA-256 hash, & directives; refuse if missing/unreadable/oversized; prompt if changed/mismatched/unsanitized]
    -> WindowsMstscLauncher.Launch(profile)
      -> MstscLaunchPlanBuilder.Build(profile)    [validates authoritative endpoint & options]
      -> WindowsMstscLocator.LocateSystemMstsc()  [resolves %SystemRoot%\System32\mstsc.exe]
      -> [If needed: exclusive CreateNew random GUID temp .rdp file; deleted on launch failure]
      -> Process.Start(ProcessStartInfo)          [UseShellExecute=false, ArgumentList]
    -> ConnectionManager.RecordLaunchAttempt()    [updates local LastLaunchedUtc only]
    -> ConfigStore.TrySave()                      [atomic write; surfaces errors explicitly]
    -> Status banner: "Launched Remote Desktop Connection for ..."
```
