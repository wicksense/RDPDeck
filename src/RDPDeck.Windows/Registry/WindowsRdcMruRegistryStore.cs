using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using RDPDeck.Core.History;
using RDPDeck.Core.Validation;

namespace RDPDeck.Windows.Registry;

/// <summary>
/// Narrowly scoped Windows Registry adapter restricted exclusively to individual MRU* values
/// under HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default (or an isolated
/// synthetic test path).
///
/// Security invariants:
/// - Never opens, modifies, or deletes the Servers branch.
/// - Never deletes registry keys — only individual validated MRU&lt;n&gt; values.
/// - Never renumbers remaining MRU values.
/// - Distinguishes absent values from existing supported, unsupported-kind, blank, and unreadable values (RDP-004).
/// - Executes MRU deletion and restoration via Enlist-First Windows Transactional Registry (TxR / KTM)
///   with fail-closed conflict/unavailability handling and cross-process named Mutex serialization (RDP-003).
/// - Uses native .NET / Win32 Registry APIs only (never invokes reg.exe, cmd.exe, or PowerShell).
/// </summary>
public sealed class WindowsRdcMruRegistryStore : IRdcMruRegistryStore, ITransactionalRdcMruRegistryStore
{
    private const string DefaultSubKeyName = "Default";

    private readonly string _defaultKeyPath;
    private readonly string _mutexName;

    public string DefaultKeyDisplayPath => $@"HKEY_CURRENT_USER\{_defaultKeyPath}";
    public string DefaultSubKeyPath => _defaultKeyPath;

    public WindowsRdcMruRegistryStore(string? baseRegistryPath = null)
    {
        var basePath = string.IsNullOrWhiteSpace(baseRegistryPath)
            ? WindowsRdcRegistryReader.DefaultBaseRegistryPath
            : baseRegistryPath.Trim('\\');

        _defaultKeyPath = $@"{basePath}\{DefaultSubKeyName}";

        // Per-session named mutex scoped strictly to this registry key path (never requires admin)
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_defaultKeyPath.ToUpperInvariant())))[..16];
        _mutexName = $@"Local\RDPDeck.RdcHistoryMutation.{hash}";
    }

    public IDisposable AcquireCrossProcessLock(TimeSpan? timeout = null)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(5);
        var mutex = new Mutex(initiallyOwned: false, name: _mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(wait);
            }
            catch (AbandonedMutexException)
            {
                // Previous instance exited abruptly while holding the mutex; we now own it safely.
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                throw new TimeoutException("Timed out waiting for another RDPDeck instance to finish modifying Windows RDC history.");
            }

            return new MutexLease(mutex);
        }
        catch
        {
            if (!acquired)
            {
                mutex.Dispose();
            }
            throw;
        }
    }

    public IReadOnlyList<RdcMruRegistryValue> ReadMruValues()
    {
        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
        if (defaultKey is null)
        {
            return [];
        }

        var results = new List<RdcMruRegistryValue>();
        foreach (var valueName in defaultKey.GetValueNames())
        {
            if (!RdcMruMatcher.TryParseMruValueName(valueName, out var index))
            {
                continue;
            }

            var probe = ProbeKeyValue(defaultKey, valueName, index);
            if (probe.State == RdcMruSlotState.SupportedValue && probe.Value is not null)
            {
                results.Add(probe.Value);
            }
        }

        return results;
    }

    public RdcMruRegistryValue? ReadSingleMruValue(string valueName)
    {
        var probe = ProbeMruSlot(valueName);
        return probe.State == RdcMruSlotState.SupportedValue ? probe.Value : null;
    }

    public RdcMruSlotProbeResult ProbeMruSlot(string valueName)
    {
        EnsureValidMruValueName(valueName, out var index);

        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
        if (defaultKey is null)
        {
            return new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        }

        var exactName = defaultKey.GetValueNames()
            .FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
        if (exactName is null)
        {
            return new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        }

        return ProbeKeyValue(defaultKey, exactName, index);
    }

    public void DeleteMruValue(string valueName)
    {
        EnsureValidMruValueName(valueName, out _);

        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: true);
        if (defaultKey is null)
        {
            return;
        }

        var exactName = defaultKey.GetValueNames()
            .FirstOrDefault(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
        if (exactName is null)
        {
            return;
        }

        // Delete ONLY this single validated MRU value; never delete keys or renumber entries.
        defaultKey.DeleteValue(exactName, throwOnMissingValue: false);
    }

    public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value)
    {
        EnsureValidMruValueName(valueName, out _);
        if (!Enum.IsDefined(valueKind))
        {
            throw new ArgumentOutOfRangeException(nameof(valueKind), "Unsupported MRU registry value kind.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("MRU endpoint value cannot be empty.", nameof(value));
        }

        // Only creates the Default subkey if it was previously absent during restoration.
        using var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_defaultKeyPath, writable: true)
            ?? throw new IOException($"Could not open registry key '{DefaultKeyDisplayPath}' for restoration.");

        var kind = valueKind == RdcMruValueKind.ExpandString
            ? RegistryValueKind.ExpandString
            : RegistryValueKind.String;

        defaultKey.SetValue(valueName, value, kind);
    }

    public AtomicMruDeleteResult TryDeleteMatchingEntriesAtomically(
        ParsedEndpoint target,
        IReadOnlyList<RdcMruRegistryValue> candidates)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(candidates);

        foreach (var candidate in candidates)
        {
            EnsureValidMruValueName(candidate.ValueName, out _);
        }

        try
        {
            if (!WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck MRU Delete", out var tx, out var beginErr))
            {
                return new AtomicMruDeleteResult(
                    AtomicMruMutationStatus.TransactionalUnavailable,
                    [],
                    $"CreateTransaction failed with Win32 error {beginErr}.");
            }

            using (tx)
            {
                if (!WindowsTransactionalRegistry.TryOpenCurrentUserSubKeyTransacted(
                        tx,
                        _defaultKeyPath,
                        WindowsTransactionalRegistry.KeyReadWrite,
                        out var txKey,
                        out var openErr))
                {
                    return openErr switch
                    {
                        WindowsTransactionalRegistry.ErrorFileNotFound => new AtomicMruDeleteResult(
                            AtomicMruMutationStatus.NothingToDelete,
                            [],
                            "Windows RDC Default registry key does not exist."),
                        5 => new AtomicMruDeleteResult(
                            AtomicMruMutationStatus.PermissionDenied,
                            [],
                            $"Access denied opening '{DefaultKeyDisplayPath}' (Win32 error 5)."),
                        6800 => new AtomicMruDeleteResult(
                            AtomicMruMutationStatus.ConflictDetected,
                            [],
                            "Registry key is currently reserved by another transaction (Win32 error 6800)."),
                        WindowsTransactionalRegistry.ErrorRmNotActive => new AtomicMruDeleteResult(
                            AtomicMruMutationStatus.TransactionalUnavailable,
                            [],
                            $"Registry transaction resource manager is not active on this hive (Win32 error {openErr})."),
                        _ => new AtomicMruDeleteResult(
                            IsTransactionSubsystemError(openErr) ? AtomicMruMutationStatus.TransactionalUnavailable : AtomicMruMutationStatus.Failed,
                            [],
                            $"RegOpenKeyTransactedW failed with Win32 error {openErr}.")
                    };
                }

                var verifiedDeleted = new List<RdcMruRegistryValue>();
                using (txKey)
                {
                    var currentNames = txKey.GetValueNames();
                    var enlisted = new List<(string ExactName, int Index, RdcMruRegistryValue ExpectedCandidate)>();
                    var enlistedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    // Step 1 (Enlist-First): Delete ONLY the explicitly backed-up candidate values inside
                    // the isolated transaction BEFORE reading live state so the Windows Configuration Manager
                    // enlists a write UoW on the Default key. Any concurrent non-transacted write will now
                    // abort this tx (6704). Never silently expand to newly discovered MRU entries.
                    foreach (var candidate in candidates)
                    {
                        var exactName = currentNames.FirstOrDefault(n =>
                            string.Equals(n, candidate.ValueName, StringComparison.OrdinalIgnoreCase));
                        if (exactName is null || !enlistedSet.Add(exactName))
                        {
                            continue;
                        }

                        EnsureValidMruValueName(exactName, out var index);

                        try
                        {
                            txKey.DeleteValue(exactName, throwOnMissingValue: true);
                            enlisted.Add((exactName, index, candidate));
                        }
                        catch (ArgumentException)
                        {
                            // Value disappeared concurrently before enlistment
                            continue;
                        }
                        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
                        {
                            WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                            return new AtomicMruDeleteResult(AtomicMruMutationStatus.PermissionDenied, [], ex.Message);
                        }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                        {
                            WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                            return new AtomicMruDeleteResult(AtomicMruMutationStatus.ConflictDetected, [], ex.Message);
                        }
                    }

                    if (enlisted.Count == 0)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruDeleteResult(
                            AtomicMruMutationStatus.NothingToDelete,
                            [],
                            "Staged MRU candidate entries were no longer present at enlistment.");
                    }

                    // Step 2 (Live Committed Verification): Read the live global registry via a
                    // non-transacted read-only handle (which does NOT abort the transaction) and confirm
                    // EVERY enlisted slot still matches its EXACT backed-up value name (ordinal),
                    // exact raw string (ordinal), exact registry value kind, and target endpoint.
                    // Normalized equivalence alone is insufficient: any difference aborts & rolls back all.
                    RegistryKey? liveReadKey;
                    try
                    {
                        liveReadKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
                    }
                    catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruDeleteResult(AtomicMruMutationStatus.PermissionDenied, [], ex.Message);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruDeleteResult(AtomicMruMutationStatus.ConflictDetected, [], ex.Message);
                    }

                    if (liveReadKey is null)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruDeleteResult(
                            AtomicMruMutationStatus.ConflictDetected,
                            [],
                            "Target registry key disappeared concurrently; transaction rolled back.");
                    }

                    using (liveReadKey)
                    {
                        foreach (var (exactName, index, expected) in enlisted)
                        {
                            var probe = ProbeKeyValue(liveReadKey, exactName, index);
                            if (probe.State != RdcMruSlotState.SupportedValue
                                || probe.Value is null
                                || !string.Equals(probe.Value.ValueName, expected.ValueName, StringComparison.Ordinal)
                                || !string.Equals(probe.Value.RawValue, expected.RawValue, StringComparison.Ordinal)
                                || probe.Value.ValueKind != expected.ValueKind
                                || !RdcMruMatcher.IsExactEndpointMatch(target, probe.Value.RawValue))
                            {
                                WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                                return new AtomicMruDeleteResult(
                                    AtomicMruMutationStatus.ConflictDetected,
                                    [],
                                    $"Slot '{exactName}' no longer matches its backed-up value name, raw string, or registry value kind; transaction rolled back with no values modified.");
                            }

                            verifiedDeleted.Add(probe.Value);
                        }
                    }
                }

                // Step 3 (Atomic Commit): If any non-transacted writer touched Default between Step 1 and Step 3,
                // CommitTransaction fails with ERROR_TRANSACTION_ALREADY_ABORTED (6704) and preserves external data.
                if (WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr))
                {
                    return new AtomicMruDeleteResult(AtomicMruMutationStatus.Committed, verifiedDeleted);
                }

                if (IsTransactionConflictError(commitErr))
                {
                    return new AtomicMruDeleteResult(
                        AtomicMruMutationStatus.ConflictDetected,
                        [],
                        $"Concurrent external registry modification aborted the transaction (Win32 error {commitErr}).");
                }

                if (IsTransactionSubsystemError(commitErr))
                {
                    return new AtomicMruDeleteResult(
                        AtomicMruMutationStatus.TransactionalUnavailable,
                        [],
                        $"Transactional registry commit unavailable (Win32 error {commitErr}).");
                }

                return new AtomicMruDeleteResult(
                    commitErr == 5 ? AtomicMruMutationStatus.PermissionDenied : AtomicMruMutationStatus.Failed,
                    [],
                    $"CommitTransaction failed with Win32 error {commitErr}.");
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return new AtomicMruDeleteResult(
                AtomicMruMutationStatus.TransactionalUnavailable,
                [],
                $"Windows Transactional Registry API is unavailable: {ex.Message}");
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return new AtomicMruDeleteResult(AtomicMruMutationStatus.PermissionDenied, [], ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return new AtomicMruDeleteResult(AtomicMruMutationStatus.Failed, [], ex.Message);
        }
    }

    public AtomicMruRestoreResult TryRestoreEntryIfAbsentAtomically(
        RdcHistoryBackupEntry entry,
        ParsedEndpoint parsedEntryEndpoint)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(parsedEntryEndpoint);

        EnsureValidMruValueName(entry.ValueName, out var index);
        if (!Enum.IsDefined(entry.ValueKind))
        {
            return new AtomicMruRestoreResult(AtomicMruMutationStatus.Failed, ErrorDetail: "Unsupported MRU registry value kind.");
        }

        if (string.IsNullOrWhiteSpace(entry.EndpointValue))
        {
            return new AtomicMruRestoreResult(AtomicMruMutationStatus.Failed, ErrorDetail: "MRU endpoint value cannot be empty.");
        }

        try
        {
            if (!WindowsTransactionalRegistry.TryBeginTransaction("RDPDeck MRU Restore", out var tx, out var beginErr))
            {
                return new AtomicMruRestoreResult(
                    AtomicMruMutationStatus.TransactionalUnavailable,
                    ErrorDetail: $"CreateTransaction failed with Win32 error {beginErr}.");
            }

            using (tx)
            {
                if (!WindowsTransactionalRegistry.TryCreateCurrentUserSubKeyTransacted(
                        tx,
                        _defaultKeyPath,
                        WindowsTransactionalRegistry.KeyReadWrite,
                        out var txKey,
                        out var createErr))
                {
                    return createErr switch
                    {
                        5 => new AtomicMruRestoreResult(AtomicMruMutationStatus.PermissionDenied, ErrorDetail: "Access denied (Win32 error 5)."),
                        6800 => new AtomicMruRestoreResult(AtomicMruMutationStatus.ConflictDetected, ErrorDetail: "Registry key reserved by another transaction (Win32 error 6800)."),
                        WindowsTransactionalRegistry.ErrorRmNotActive => new AtomicMruRestoreResult(
                            AtomicMruMutationStatus.TransactionalUnavailable,
                            ErrorDetail: $"Registry transaction resource manager is not active on this hive (Win32 error {createErr})."),
                        _ => new AtomicMruRestoreResult(
                            IsTransactionSubsystemError(createErr) ? AtomicMruMutationStatus.TransactionalUnavailable : AtomicMruMutationStatus.Failed,
                            ErrorDetail: $"RegCreateKeyTransactedW failed with Win32 error {createErr}.")
                    };
                }

                using (txKey)
                {
                    var kind = entry.ValueKind == RdcMruValueKind.ExpandString
                        ? RegistryValueKind.ExpandString
                        : RegistryValueKind.String;

                    // Step 1 (Enlist-First): Stage the restored value inside the isolated transaction
                    // so any concurrent non-transacted write to Default aborts this transaction (6704).
                    try
                    {
                        txKey.SetValue(entry.ValueName, entry.EndpointValue, kind);
                    }
                    catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruRestoreResult(AtomicMruMutationStatus.PermissionDenied, ErrorDetail: ex.Message);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruRestoreResult(AtomicMruMutationStatus.ConflictDetected, ErrorDetail: ex.Message);
                    }

                    // Step 2 (Live Committed Occupancy Check): Inspect live global registry via non-transacted
                    // read-only handle. ONLY proceed to commit if slot is genuinely Absent (RDP-004).
                    RegistryKey? liveReadKey;
                    try
                    {
                        liveReadKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_defaultKeyPath, writable: false);
                    }
                    catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruRestoreResult(AtomicMruMutationStatus.PermissionDenied, ErrorDetail: ex.Message);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);
                        return new AtomicMruRestoreResult(AtomicMruMutationStatus.ConflictDetected, ErrorDetail: ex.Message);
                    }

                    using (liveReadKey)
                    {
                        if (liveReadKey is not null)
                        {
                            var exactName = liveReadKey.GetValueNames()
                                .FirstOrDefault(n => string.Equals(n, entry.ValueName, StringComparison.OrdinalIgnoreCase));
                            if (exactName is not null)
                            {
                                var probe = ProbeKeyValue(liveReadKey, exactName, index);
                                if (probe.State != RdcMruSlotState.Absent)
                                {
                                    WindowsTransactionalRegistry.TryRollbackTransaction(tx, out _);

                                    return probe.State switch
                                    {
                                        RdcMruSlotState.SupportedValue when probe.Value is not null
                                            && string.Equals(probe.Value.RawValue, entry.EndpointValue, StringComparison.Ordinal)
                                            && probe.Value.ValueKind == entry.ValueKind =>
                                            new AtomicMruRestoreResult(AtomicMruMutationStatus.AlreadyIdentical),

                                        RdcMruSlotState.SupportedValue when probe.Value is not null =>
                                            new AtomicMruRestoreResult(
                                                AtomicMruMutationStatus.ConflictDetected,
                                                new RdcHistoryRestoreConflict(entry.ValueName, entry.EndpointValue, probe.Value.RawValue)),

                                        RdcMruSlotState.UnsupportedValueKind =>
                                            new AtomicMruRestoreResult(
                                                AtomicMruMutationStatus.ConflictDetected,
                                                new RdcHistoryRestoreConflict(
                                                    entry.ValueName,
                                                    entry.EndpointValue,
                                                    $"[Existing {probe.RawKindDescription ?? "unsupported"} registry value]")),

                                        RdcMruSlotState.BlankOrMalformedValue =>
                                            new AtomicMruRestoreResult(
                                                AtomicMruMutationStatus.ConflictDetected,
                                                new RdcHistoryRestoreConflict(
                                                    entry.ValueName,
                                                    entry.EndpointValue,
                                                    probe.Detail ?? "[Existing blank or malformed registry value]")),

                                        _ => new AtomicMruRestoreResult(
                                            AtomicMruMutationStatus.Failed,
                                            ErrorDetail: probe.Detail ?? "Could not safely inspect existing registry slot.")
                                    };
                                }
                            }
                        }
                    }
                }

                // Step 3 (Atomic Commit)
                if (WindowsTransactionalRegistry.TryCommitTransaction(tx, out var commitErr))
                {
                    return new AtomicMruRestoreResult(AtomicMruMutationStatus.Committed);
                }

                if (IsTransactionConflictError(commitErr))
                {
                    return new AtomicMruRestoreResult(
                        AtomicMruMutationStatus.ConflictDetected,
                        new RdcHistoryRestoreConflict(
                            entry.ValueName,
                            entry.EndpointValue,
                            $"[Concurrent external modification aborted restore (Win32 error {commitErr}); slot preserved]"),
                        $"Concurrent external modification aborted restore (Win32 error {commitErr}).");
                }

                if (IsTransactionSubsystemError(commitErr))
                {
                    return new AtomicMruRestoreResult(
                        AtomicMruMutationStatus.TransactionalUnavailable,
                        ErrorDetail: $"Transactional registry commit unavailable (Win32 error {commitErr}).");
                }

                return new AtomicMruRestoreResult(
                    commitErr == 5 ? AtomicMruMutationStatus.PermissionDenied : AtomicMruMutationStatus.Failed,
                    ErrorDetail: $"CommitTransaction failed with Win32 error {commitErr}.");
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return new AtomicMruRestoreResult(
                AtomicMruMutationStatus.TransactionalUnavailable,
                ErrorDetail: $"Windows Transactional Registry API is unavailable: {ex.Message}");
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return new AtomicMruRestoreResult(AtomicMruMutationStatus.PermissionDenied, ErrorDetail: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return new AtomicMruRestoreResult(AtomicMruMutationStatus.Failed, ErrorDetail: ex.Message);
        }
    }

    private static bool IsTransactionConflictError(int win32Error) =>
        win32Error is WindowsTransactionalRegistry.ErrorTransactionAborted
            or WindowsTransactionalRegistry.ErrorTransactionNotActive
            or 6704 // ERROR_TRANSACTION_ALREADY_ABORTED
            or 6800; // ERROR_TRANSACTIONAL_CONFLICT

    private static bool IsTransactionSubsystemError(int win32Error) =>
        win32Error is 50 or 120 or 126 or 127
            || (win32Error is >= 6700 and <= 6899 && !IsTransactionConflictError(win32Error));

    public static RdcMruSlotProbeResult ProbeKeyValue(RegistryKey key, string exactName, int index)
    {
        RegistryValueKind kind;
        try
        {
            kind = key.GetValueKind(exactName);
        }
        catch (IOException)
        {
            // Value may have disappeared between GetValueNames() and GetValueKind()
            var stillPresent = key.GetValueNames()
                .Any(n => string.Equals(n, exactName, StringComparison.OrdinalIgnoreCase));
            return stillPresent
                ? new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Unreadable, Detail: "Registry value could not be queried.")
                : new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Absent);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Unreadable, Detail: ex.Message);
        }

        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.UnsupportedValueKind,
                RawKindDescription: kind.ToString(),
                Detail: $"[Existing {kind} registry value]");
        }

        object? rawObj;
        try
        {
            rawObj = key.GetValue(exactName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return new RdcMruSlotProbeResult(exactName, RdcMruSlotState.Unreadable, RawKindDescription: kind.ToString(), Detail: ex.Message);
        }

        if (rawObj is not string rawValue)
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.BlankOrMalformedValue,
                RawKindDescription: kind.ToString(),
                Detail: "[Existing non-string registry value]");
        }

        if (rawValue.Length == 0)
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.BlankOrMalformedValue,
                RawKindDescription: kind.ToString(),
                Detail: "[Existing empty string value]");
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new RdcMruSlotProbeResult(
                ValueName: exactName,
                State: RdcMruSlotState.BlankOrMalformedValue,
                RawKindDescription: kind.ToString(),
                Detail: "[Existing whitespace-only string value]");
        }

        var mappedKind = kind == RegistryValueKind.ExpandString
            ? RdcMruValueKind.ExpandString
            : RdcMruValueKind.String;

        var entry = new RdcMruRegistryValue(exactName, mappedKind, rawValue, index);
        return new RdcMruSlotProbeResult(exactName, RdcMruSlotState.SupportedValue, entry, kind.ToString());
    }

    private static void EnsureValidMruValueName(string valueName, out int index)
    {
        if (!RdcMruMatcher.TryParseMruValueName(valueName, out index))
        {
            throw new InvalidOperationException(
                $"Registry modification denied: '{valueName}' is not a valid MRU value name.");
        }
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            mutex.Dispose();
        }
    }
}
