# RDPDeck Security & Privacy Model

## Design Principles

RDPDeck is designed with a minimal local attack surface:

1. **Zero Network Activity:** RDPDeck never opens network sockets, sends pings, scans ports, queries DNS, checks host reachability, phones home, or checks for updates. All network communication occurs exclusively inside Microsoft's native `mstsc.exe` after explicit user action.
2. **Zero Credential Access:** RDPDeck never reads, decrypts, stores, logs, or exports RDP passwords or Windows Credential Manager entries.
3. **Narrowly Scoped Windows RDC Registry Access:** Discovery reads `HKCU\Software\Microsoft\Terminal Server Client\Default` and `...\Servers` strictly read-only (`writable: false`, `RegistryValueOptions.DoNotExpandEnvironmentNames`). As a single, narrowly scoped exception to read-only access, RDPDeck supports explicitly user-confirmed deletion and backup restoration of individual validated `MRU<n>` values strictly under `HKCU\Software\Microsoft\Terminal Server Client\Default`.
   - `HKCU\Software\Microsoft\Terminal Server Client\Servers` is **never** modified or deleted (username hints, cached certificates, saved credentials, and `.rdp` files are never touched).
   - Entire registry keys are **never** deleted, remaining MRU values are **never** renumbered, and general-purpose registry editing is never exposed.
   - All registry operations use native .NET `Microsoft.Win32.Registry` APIs (never PowerShell, `cmd.exe`, `reg.exe`, or external scripts).
   - Matching uses strict complete endpoint comparison (including ports) without substrings, wildcards, or DNS resolution.
   - Before any deletion, a local backup containing only the affected MRU value names, value types, endpoint values, and UTC timestamp is written atomically to `%LOCALAPPDATA%\RDPDeck\Backups\RdcHistory\` (excluded from configuration exports); deletion aborts immediately if backup creation fails.
   - Each matching MRU value is re-read and re-validated immediately before deletion to protect against concurrent edits, and post-deletion registry state is verified before reporting success.
   - Backup restoration validates value names (`MRU<digits>`) and endpoint syntax and **never overwrites** unrelated existing MRU values, reporting conflicts explicitly.
   - If `mstsc.exe` is currently open, RDPDeck warns the user before proceeding and never terminates running RDC processes or sessions.
4. **Least Privilege:** The application manifest specifies `requestedExecutionLevel level="asInvoker"`. No administrator privileges are requested or required.

## Untrusted Input Boundaries

All external inputs are treated as untrusted and validated strictly before use:

| Input Source | Safeguards |
| --- | --- |
| Windows RDC Registry (`MRU*`, `Servers`) | Read-only discovery; environment variables not expanded; non-string types ignored; every endpoint and username validated before inclusion; malformed/malicious entries skipped without failing discovery. Authorized writes are hard-guarded to individual `MRU<digits>` values under `Default` only. |
| Local RDC History Backups (`Backups\RdcHistory\`) | 512 KB limit; schema version check; every value name strictly verified as `MRU<digits>` and every endpoint validated via `EndpointParser` before loading or restoring; excluded from portable configuration exports. |
| Manual User Input | Strict IPv4 (4-octet, no leading-zero octal), IPv6 (strict `AddressFamily.InterNetworkV6`), RFC-compatible hostnames, port range `1..65535`; rejects control characters, whitespace, shell metacharacters, and leading `/` or `-`. |
| Imported `.rdp` Files | 256 KB & 2,000-line limits; UTF-8/UTF-16 decoding; strips `password 51`, `password`, `signature`, `signscope`, and all `:b:` binary blobs; blocks security-weakening directives (`authentication level:i:0`, `enablecredsspsupport:i:0`, `negotiate security layer:i:0`) and dangerous execution/redirection directives (`alternate shell`, `remoteapplication*`, `drivestoredirect`, `devicestoredirect`). |
| Imported JSON Configs | 5 MB limit; schema version check; full re-validation of every endpoint, port, gateway, resolution, and username; clears machine-specific `.rdp` paths; validates Base64 custom icons by magic bytes (PNG/ICO/BMP) and 128 KB size limit; keeps `LaunchAtSignIn` disabled on import. |

## Safe Process Execution

- `WindowsMstscLocator` resolves `mstsc.exe` strictly inside `Environment.GetFolderPath(Environment.SpecialFolder.System)` (`%SystemRoot%\System32\mstsc.exe`) and verifies path containment. It never searches `PATH` and never allows configuration files to choose an executable or arbitrary CLI switches.
- `WindowsMstscLauncher` uses `ProcessStartInfo` with `UseShellExecute = false`, `WorkingDirectory = System32`, and `ArgumentList.Add(...)`. It never invokes `cmd.exe`, PowerShell, or string-concatenated command lines.
- Temporary `.rdp` files are generated **only** when technically required (explicit RD Gateway or explicit user-overridden username), use strictly alphanumeric/GUID filenames under `%LOCALAPPDATA%\RDPDeck\launch\`, contain only validated safe settings, and never weaken RDP certificate verification or NLA/CredSSP.
- Diagnostic warnings avoid recording sensitive endpoints or usernames.
