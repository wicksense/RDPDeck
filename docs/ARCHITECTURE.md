# RDPDeck Architecture

RDPDeck is organized into three production projects and two test projects with a clean boundary between platform-independent core logic, Windows OS integration, and the WPF presentation layer.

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
├── scripts/                     # Packaging & PE architecture verification scripts
├── docs/                        # Architecture, security, and manual testing documentation
└── .github/workflows/ci.yml     # Multi-architecture CI (ubuntu-latest, windows-latest, windows-11-arm)
```

## Layer Responsibilities

### 1. `RDPDeck.Core` (`net10.0`)

Contains all domain models, validation, parsing, storage, and query logic with no Windows API dependencies so that core business rules and security invariants run natively in tests on Linux and Windows:

- **`Models/ConnectionModels.cs`**: Data contracts for `ConnectionProfile`, `RdpConnectionOptions`, `ConnectionGroup`, `CustomIconAsset`, `AppPreferences`, and versioned `RdpDeckConfig`.
- **`Validation/EndpointParser.cs`**: Strict untrusted-input parser for IPv4, IPv6 (bracketed/unbracketed), hostnames, FQDNs, ports, RD Gateways, username hints, `.rdp` file paths, resolutions, and custom icon image headers. Performs zero DNS lookups.
- **`Discovery/RdcDiscoveryService.cs`**: Defines `IRdcRegistryReader` and implements deduplication, metadata-preserving merging, and persistent local exclusion enforcement (`DeletedDiscoveredExclusions`) across `Default` MRU and `Servers` history.
- **`History/RdcHistoryModels.cs`, `RdcMruMatcher.cs`, `RdcHistoryBackupStore.cs`, & `RdcHistoryManager.cs`**: Defines narrowly scoped `IRdcMruRegistryStore` and `IRdcProcessInspector`, strict complete-endpoint MRU matching (no substrings/wildcards/DNS), atomic local MRU backups under `%LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\`, live re-validation and post-verification of MRU deletions, and conflict-safe restoration.
- **`RdpFiles/RdpFileParser.cs`**: Safely decodes UTF-8/UTF-16 `.rdp` files, extracts supported settings, strips credentials/binary blobs, blocks security-weakening directives, and reports unsupported keys transparently.
- **`Launching/MstscLaunchPlanBuilder.cs`**: Defines `IRdpLauncher` and builds argument lists (`MstscLaunchPlan`). Produces direct `/v:<target>` launches for ordinary connections and only requests a minimal sanitized `.rdp` file when an explicit RD Gateway or user-overridden username requires one.
- **`Storage/ConfigStore.cs` & `ConfigPortabilityService.cs`**: Atomic JSON persistence with corruption preservation, portable export/import validation, merging, replacement, and preference reset.
- **`Query/ConnectionQueryService.cs` & `Services/ConnectionManager.cs`**: Search, sorting, section grouping (Favorites, Recently Launched, Groups, Ungrouped), and connection/group mutations.

### 2. `RDPDeck.Windows` (`net10.0-windows`)

Encapsulates Windows-specific OS integration behind thin, testable adapters:

- **`Registry/WindowsRdcRegistryReader.cs`**: Strictly read-only `IRdcRegistryReader` using `HKCU\Software\Microsoft\Terminal Server Client\{Default,Servers}` (accepts an isolated synthetic base path for automated tests).
- **`Registry/WindowsRdcMruRegistryStore.cs`**: Narrowly scoped `IRdcMruRegistryStore` restricted exclusively to individual validated `MRU<digits>` values under `HKCU\Software\Microsoft\Terminal Server Client\Default` via native .NET Registry APIs. Never touches `Servers`, never deletes keys, never renumbers remaining MRU values.
- **`Integration/WindowsRdcProcessInspector.cs`**: Read-only `IRdcProcessInspector` detecting whether `mstsc.exe` is currently running so RDPDeck can warn the user before editing MRU history (never terminates RDC processes).
- **`Launching/WindowsMstscLauncher.cs` & `WindowsMstscLocator.cs`**: Resolves `mstsc.exe` strictly within `%SystemRoot%\System32` and launches via `ProcessStartInfo` with `UseShellExecute = false` and `ArgumentList`.
- **`Integration/WindowsThemeHelper.cs`**: Reads `AppsUseLightTheme` (read-only) and applies Windows 11 DWM immersive dark title bar and rounded window corners (`dwmapi.dll`).
- **`Integration/WindowsStartupManager.cs`**: Opt-in per-user startup registration under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
- **`Integration/WindowsTrayIcon.cs`**: Pure Win32 `Shell_NotifyIconW` system tray icon with native popup menu (zero WinForms dependencies, native x64 and ARM64).

### 3. `RDPDeck` (`net10.0-windows`, WPF)

Lightweight MVVM desktop shell built purely on .NET 10 WPF:

- **`ViewModels/`**: `ObservableObject`, `RelayCommand`, `ConnectionTileViewModel`, `ConnectionSectionViewModel`, and `MainViewModel`.
- **`Services/`**: `ThemeManager` (coordinates .NET 10 `Application.ThemeMode`, semantic `LightTheme.xaml`/`DarkTheme.xaml` dictionaries, DWM chrome, and live OS theme updates) and `IconHelper` (24×24 built-in vector paths + Base64 custom icon decoding).
- **`Views/` & `MainWindow.xaml`**: Main tile/list dashboard plus focused modal dialogs for connection editing, group management, hidden & deleted excluded connections, `.rdp` import review, Windows RDC history removal confirmation, Windows RDC history backup restoration, and settings/portability.

## Launch Data Flow

```text
User clicks tile
  -> MainViewModel.LaunchConnection(tile)
    -> WindowsMstscLauncher.Launch(profile)
      -> MstscLaunchPlanBuilder.Build(profile)    [validates endpoint & options]
      -> WindowsMstscLocator.LocateSystemMstsc()  [resolves %SystemRoot%\System32\mstsc.exe]
      -> Process.Start(ProcessStartInfo)          [UseShellExecute=false, ArgumentList]
    -> ConnectionManager.RecordLaunchAttempt()    [updates local LastLaunchedUtc only]
    -> ConfigStore.Save()                         [atomic write]
    -> Status banner: "Launched Remote Desktop Connection for ..."
```
