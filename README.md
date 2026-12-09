# RDPDeck

**RDPDeck** is a lightweight, modern Windows 11 desktop application for organizing and launching Microsoft Remote Desktop Connection (`mstsc.exe`) sessions.

> **Important:** RDPDeck is strictly a local graphical bookmark organizer and launcher for Windows' built-in Remote Desktop Connection client (`mstsc.exe`). **RDPDeck is not an RDP client** and does not implement the RDP protocol, establish network connections, or access remote computers itself.

## Screenshots

*Rendered directly from the RDPDeck WPF interface using fictional synthetic connection data via the development-only [RDPDeck.ScreenshotGenerator](tools/RDPDeck.ScreenshotGenerator) harness on Windows CI (`RenderTargetBitmap` @ 192 DPI).*

### Main Dashboard — Light & Dark Modes

| Light Mode (Grid View) | Dark Mode (Grid View) |
| :---: | :---: |
| ![RDPDeck Main Dashboard Light Mode](docs/screenshots/01-main-light.png) | ![RDPDeck Main Dashboard Dark Mode](docs/screenshots/02-main-dark.png) |

### Compact List View & Connection Context Menu

| Compact List View | Connection Context Menu |
| :---: | :---: |
| ![RDPDeck Compact List View](docs/screenshots/03-compact-list.png) | ![RDPDeck Connection Context Menu](docs/screenshots/04-context-menu.png) |

### Connection Editor, Settings & Windows RDC History Removal

| Edit Connection Dialog | Settings Dialog | Windows RDC History Removal Confirmation |
| :---: | :---: | :---: |
| ![Edit Connection Dialog](docs/screenshots/05-connection-editor.png) | ![Settings Dialog](docs/screenshots/06-settings-dialog.png) | ![Confirm Remove from Windows RDC History](docs/screenshots/07-confirm-remove-rdc-history.png) |

## Features

- **Automatic RDC history discovery (read-only):** On first launch and on refresh, discovers existing connections from the current user's Windows Remote Desktop Connection history (`MRU` entries and saved `Servers` subkeys with username hints) with zero setup required.
- **One-click native launch:** Click any connection tile or compact list row to immediately launch `%SystemRoot%\System32\mstsc.exe` with safe, shell-free arguments.
- **Modern Windows 11 interface:** Light mode, Dark mode, and Windows System theme with native Fluent styling, high-DPI awareness, keyboard navigation, and accessible controls.
- **Flexible views & organization:** Grid tiles (Small / Medium / Large) and Compact List views, Favorites, Recently Launched, user-defined Groups (create, rename, reorder, delete), custom ordering, search across name/endpoint/description/username/group, and sorting by custom order, name, or recently launched.
- **Connection management:** Add manual connections (IPv4, IPv6, hostnames, FQDNs, custom ports), edit friendly names and descriptions, maintain multiple distinct profiles for the same endpoint, duplicate connections, hide connections, delete local connections (with persistent auto-discovery exclusions and independent local restoration), explicitly remove matching entries from Windows RDC MRU history with automatic local backups and conflict-safe restoration, and choose built-in or portable custom icons.
- **Optional per-connection RDC settings:** Configure full-screen (`/f`), multi-monitor (`/multimon`), custom resolution (`/w:` / `/h:`), administrative session (`/admin`), username hint, RD Gateway, or an associated `.rdp` file, plus safe `.rdp` file importing with transparent security and unsupported-setting reporting.
- **Portable configuration:** Versioned human-readable JSON stored in `%LOCALAPPDATA%\RDPDeck\config.json` with atomic writes, corruption backup recovery, and portable Export / Import (Merge or Replace) across Windows x64 and ARM64 machines.
- **Optional desktop conveniences:** Minimize after launch, remember window bounds, minimize to system tray (zero WinForms dependencies), and opt-in launch at Windows sign-in (disabled by default).

## Supported Platforms

- **Operating System:** Windows 11 (64-bit)
- **Architectures:**
  - **Windows x64 (`win-x64`)** — native 64-bit x86-64 build
  - **Windows ARM64 (`win-arm64`)** — native ARM64 build with zero x64 emulation required
- **Privileges:** Runs strictly as a standard user (`asInvoker`); never requires administrator privileges.

### Native ARM64 and x64 Support

RDPDeck is built from a single C# / WPF codebase targeting `.NET 10` (LTS) with zero third-party runtime packages. Separate architecture-specific release packages are published for `win-x64` and `win-arm64`, ensuring the `RDPDeck.exe` application host and all native runtime components match the target CPU architecture. Architecture verification scripts (`scripts/verify-arch.py` and `scripts/Verify-Architecture.ps1`) inspect PE headers and CLR metadata to verify that every native/ReadyToRun binary matches the target architecture while accurately distinguishing architecture-neutral managed (`ILOnly`) assemblies.

## Portable Deployment

No installer or administrator privileges are required.

1. Download the ZIP archive for your architecture:
   - **Framework-dependent** (smaller; requires [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) matching your CPU architecture):
     - `RDPDeck-win-x64.zip`
     - `RDPDeck-win-arm64.zip`
   - **Self-contained** (includes the .NET 10 Desktop Runtime; no separate runtime install needed):
     - `RDPDeck-win-x64-self-contained.zip`
     - `RDPDeck-win-arm64-self-contained.zip`
2. Verify the package checksum against `SHA256SUMS*.txt`:
   ```powershell
   Get-FileHash .\RDPDeck-win-arm64-self-contained.zip -Algorithm SHA256
   ```
3. Extract the ZIP to any writable folder (for example, `%LOCALAPPDATA%\Programs\RDPDeck`) and run `RDPDeck.exe`.

## Development, Build & Test Instructions

### Prerequisites

- **.NET 10 SDK** pinned in `global.json` (`10.0.405` or later patch).
- **Linux development:** Supported for coding, platform-independent unit testing (`RDPDeck.Core.Tests`), and cross-compiling Windows projects via `EnableWindowsTargeting`.
- **Windows x64 / ARM64 development & CI:** Required for executing `RDPDeck.Windows.Tests`, running the WPF application, and producing authoritative signed/manifested Windows release builds.

### Linux Workflow

```bash
# Restore and build all projects (including cross-compiled Windows projects)
dotnet build RDPDeck.sln -c Release

# Run platform-independent unit tests
dotnet test tests/RDPDeck.Core.Tests/RDPDeck.Core.Tests.csproj -c Release

# Cross-compile portable ZIP packages and verify PE architectures
./scripts/build-packages.sh
```

> **Note:** `RDPDeck.Windows.Tests` and interactive WPF execution require Windows and run in GitHub Actions on `windows-latest` (x64) and `windows-11-arm` (native ARM64).

### Windows Workflow (x64 or Native ARM64)

```powershell
# Build solution
dotnet build RDPDeck.sln -c Release

# Run platform-independent and Windows integration/smoke tests
dotnet test tests/RDPDeck.Core.Tests/RDPDeck.Core.Tests.csproj -c Release
dotnet test tests/RDPDeck.Windows.Tests/RDPDeck.Windows.Tests.csproj -c Release

# Package native portable ZIPs, verify PE architectures, and generate SHA-256 checksums
.\scripts\build-packages.ps1 -Rid win-x64   # or -Rid win-arm64, or -Rid all

# Optional (dev-only): regenerate high-DPI PNG screenshots using fictional synthetic data
dotnet run --project tools/RDPDeck.ScreenshotGenerator/RDPDeck.ScreenshotGenerator.csproj -c Release -- --output artifacts/screenshots --dpi-scale 2.0
```

Screenshots can also be regenerated on demand via the manually triggered **Generate Screenshots** GitHub Actions workflow (`.github/workflows/screenshots.yml`), which runs strictly outside production packaging and uploads PNGs as workflow artifacts.

## Configuration Storage & Portability

RDPDeck stores its local configuration in:

```text
%LOCALAPPDATA%\RDPDeck\config.json
```

- Uses a versioned (`schemaVersion: 1`), human-readable JSON format.
- Uses atomic writes (write to temporary file, flush to disk, atomic move) while keeping a `config.json.bak` backup.
- If `config.json` is ever corrupted, RDPDeck preserves a timestamped backup (`config.corrupt.<timestamp>.json`), warns the user, and falls back cleanly without silently destroying data.
- **Export / Import:**
  - **Export** produces a portable JSON file usable across Windows x64 and ARM64 machines. Custom icons are embedded inline as validated Base64 data (max 128 KB, PNG/ICO/BMP) rather than machine-specific paths. Machine-specific window bounds, sign-in startup preference, and local `.rdp` file paths are stripped automatically.
  - **Import & Merge** merges groups, custom icons, connections, and hidden keys without discarding existing data.
  - **Import & Replace** validates the entire import first and requires explicit confirmation before replacing active configuration.
  - **No passwords, credential blobs, or authentication secrets are ever stored or exported.**

## Automatic RDC History Discovery & Management

On startup (when enabled) and whenever you click **Refresh** (`F5`), RDPDeck reads the following current-user Windows Registry locations strictly **read-only**:

- `HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default` (`MRU0`, `MRU1`, ...)
- `HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Servers` (server subkeys and optional `UsernameHint` values)

Key behaviors:
- Deduplicates equivalent entries (such as case differences, default port `3389`, and equivalent IPv6 textual forms) **without performing DNS lookups**.
- Preserves original endpoint strings and keeps distinct hostnames, distinct ports, and multiple manually configured profiles separate.
- Preserves all user-customized metadata (friendly names, groups, favorites, descriptions, icons, custom ordering, RDC options) across refreshes.
- **Hide from RDPDeck:** Hides a connection locally while preserving its metadata in RDPDeck; Windows RDC history is never modified.
- **Delete from RDPDeck:** Removes the local profile and records a persistent local exclusion for discovered connections so they do not reappear on refresh or restart; Windows RDC history is never modified. Locally deleted discovered connections can be restored later from **Hidden & Deleted Connections** independently of Windows RDC history.
- **Remove from Windows RDC History:** Enabled only when exact matching `MRU*` entries exist under `HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default`. After explicit user confirmation (warning if `mstsc.exe` is currently open), RDPDeck writes a local backup under `%LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\` (excluded from portable config exports), re-validates and deletes only matching `MRU*` values without renumbering remaining entries or touching `Servers`, verifies the resulting registry state, removes only the selected RDPDeck profile, and records a persistent local exclusion.
- **Restore Windows RDC History:** Available in **Settings → Windows RDC History & Recovery** to restore backed-up `MRU*` entries without ever overwriting unrelated existing MRU values; conflicts and errors are reported explicitly.

## How Native RDC Handles Saved Credentials

RDPDeck does not read, decrypt, store, or manage RDP credentials. When you click a tile, RDPDeck launches Windows' built-in `%SystemRoot%\System32\mstsc.exe`. Native `mstsc.exe` automatically reuses any credentials you have saved in **Windows Credential Manager** on that computer, prompts for credentials when needed, and enforces standard Windows TLS/NLA certificate verification. When moving an exported RDPDeck configuration to another Windows machine, Windows Credential Manager remains managed independently on each computer.

## Security & Privacy Design

RDPDeck operates **100% offline** with zero telemetry, analytics, or network requests:

- Does **not** open sockets, ping hosts, scan ports, perform DNS queries, or check remote host availability.
- Does **not** retrieve, decrypt, store, or export RDP passwords or Windows Credential Manager secrets.
- Locates `mstsc.exe` strictly inside `%SystemRoot%\System32` (never via `PATH`) and invokes it directly with `UseShellExecute = false` and `ProcessStartInfo.ArgumentList` (never via `cmd.exe` or PowerShell).
- Treats registry entries, imported `.rdp` files, imported JSON configs, and user input as untrusted data; strictly validates endpoints, ports, gateways, and paths to prevent command/argument injection.
- Strips embedded credentials (`password 51`, `signature`, binary blobs) and blocks security-weakening settings (`authentication level:i:0`, `enablecredsspsupport:i:0`, `alternate shell`, drive redirection) when importing `.rdp` files.
- Reports local process-launch status accurately (launching `mstsc.exe` is never represented as a successful remote connection).

See [docs/SECURITY.md](docs/SECURITY.md) and [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for full details.

## Known Limitations

- RDPDeck targets Windows 11 (x64 and ARM64) only; Linux is supported strictly for development, unit testing, and cross-compilation.
- Because RDPDeck does not monitor remote hosts, tiles intentionally do not display online/offline status indicators or session connection status.
- Importing `.rdp` files with advanced or enterprise-specific directives preserves unsupported keys for reference rather than automatically applying unvalidated settings; users needing full unmodified `.rdp` directives can associate an existing `.rdp` file directly in the connection editor.
- Authoritative release packaging and native execution validation must be performed on Windows x64 and Windows ARM64 systems (see [docs/MANUAL-TESTING-CHECKLIST.md](docs/MANUAL-TESTING-CHECKLIST.md)).

## License

Licensed under the [MIT License](LICENSE). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for runtime redistribution notices.
