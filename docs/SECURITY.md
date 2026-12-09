# RDPDeck Security & Privacy Model

## Design Principles

RDPDeck is designed with a minimal local attack surface:

1. **Zero Network Activity:** RDPDeck never opens network sockets, sends pings, scans ports, queries DNS, checks host reachability, phones home, or checks for updates. All network communication occurs exclusively inside Microsoft's native `mstsc.exe` after explicit user action.
2. **Zero Credential Access:** RDPDeck never reads, decrypts, stores, logs, or exports RDP passwords or Windows Credential Manager entries.
3. **Read-Only Windows RDC History:** RDPDeck opens `HKCU\Software\Microsoft\Terminal Server Client\Default` and `...\Servers` with `writable: false` and `RegistryValueOptions.DoNotExpandEnvironmentNames`. It never modifies or deletes Windows RDC history.
4. **Least Privilege:** The application manifest specifies `requestedExecutionLevel level="asInvoker"`. No administrator privileges are requested or required.

## Untrusted Input Boundaries

All external inputs are treated as untrusted and validated strictly before use:

| Input Source | Safeguards |
| --- | --- |
| Windows RDC Registry (`MRU*`, `Servers`) | Read-only access; environment variables not expanded; non-string types ignored; every endpoint and username validated before inclusion; malformed/malicious entries skipped without failing discovery. |
| Manual User Input | Strict IPv4 (4-octet, no leading-zero octal), IPv6 (strict `AddressFamily.InterNetworkV6`), RFC-compatible hostnames, port range `1..65535`; rejects control characters, whitespace, shell metacharacters, and leading `/` or `-`. |
| Imported `.rdp` Files | 256 KB & 2,000-line limits; UTF-8/UTF-16 decoding; strips `password 51`, `password`, `signature`, `signscope`, and all `:b:` binary blobs; blocks security-weakening directives (`authentication level:i:0`, `enablecredsspsupport:i:0`, `negotiate security layer:i:0`) and dangerous execution/redirection directives (`alternate shell`, `remoteapplication*`, `drivestoredirect`, `devicestoredirect`). |
| Imported JSON Configs | 5 MB limit; schema version check; full re-validation of every endpoint, port, gateway, resolution, and username; clears machine-specific `.rdp` paths; validates Base64 custom icons by magic bytes (PNG/ICO/BMP) and 128 KB size limit; keeps `LaunchAtSignIn` disabled on import. |

## Safe Process Execution

- `WindowsMstscLocator` resolves `mstsc.exe` strictly inside `Environment.GetFolderPath(Environment.SpecialFolder.System)` (`%SystemRoot%\System32\mstsc.exe`) and verifies path containment. It never searches `PATH` and never allows configuration files to choose an executable or arbitrary CLI switches.
- `WindowsMstscLauncher` uses `ProcessStartInfo` with `UseShellExecute = false`, `WorkingDirectory = System32`, and `ArgumentList.Add(...)`. It never invokes `cmd.exe`, PowerShell, or string-concatenated command lines.
- Temporary `.rdp` files are generated **only** when technically required (explicit RD Gateway or explicit user-overridden username), use strictly alphanumeric/GUID filenames under `%LOCALAPPDATA%\RDPDeck\launch\`, contain only validated safe settings, and never weaken RDP certificate verification or NLA/CredSSP.
- Diagnostic warnings avoid recording sensitive endpoints or usernames.
