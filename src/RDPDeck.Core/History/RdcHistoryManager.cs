using System.Security;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.History;

/// <summary>
/// Orchestrates serialized, backed-up, post-verified deletion and conflict-safe restoration
/// of individual Windows RDC MRU values under HKCU\Software\Microsoft\Terminal Server Client\Default.
/// </summary>
public sealed class RdcHistoryManager
{
    private readonly IRdcMruRegistryStore _registryStore;
    private readonly IRdcHistoryBackupStore _backupStore;
    private readonly IRdcProcessInspector? _processInspector;
    private readonly Func<IDisposable>? _crossProcessLockFactory;
    private readonly bool _requireTransactionalMutations;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _inProcessLock = new();

    public RdcHistoryManager(
        IRdcMruRegistryStore registryStore,
        IRdcHistoryBackupStore backupStore,
        Func<DateTimeOffset>? clock = null,
        IRdcProcessInspector? processInspector = null,
        Func<IDisposable>? crossProcessLockFactory = null,
        bool requireTransactionalMutations = false)
    {
        _registryStore = registryStore ?? throw new ArgumentNullException(nameof(registryStore));
        _backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _processInspector = processInspector;
        _crossProcessLockFactory = crossProcessLockFactory;
        _requireTransactionalMutations = requireTransactionalMutations;
    }

    public IReadOnlyList<RdcMruRegistryValue> FindMatchingEntries(string rawEndpoint, int? explicitPort = null)
    {
        var parsed = EndpointParser.TryParse(rawEndpoint, explicitPort);
        if (!parsed.IsValid || parsed.Endpoint is null)
        {
            return [];
        }

        try
        {
            var current = _registryStore.ReadMruValues();
            return RdcMruMatcher.FindMatches(current, parsed.Endpoint);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return [];
        }
    }

    public RdcHistoryDeleteResult DeleteMatchingEntries(
        string rawEndpoint,
        int? explicitPort = null,
        string? friendlyName = null)
    {
        var parsed = EndpointParser.TryParse(rawEndpoint, explicitPort);
        if (!parsed.IsValid || parsed.Endpoint is null)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.Failed,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: false,
                Message: "Cannot remove Windows RDC history for an invalid endpoint.",
                ErrorDetail: parsed.ErrorMessage);
        }

        lock (_inProcessLock)
        {
            IDisposable? crossProcessLease = null;
            try
            {
                crossProcessLease = _crossProcessLockFactory?.Invoke();
            }
            catch (TimeoutException ex)
            {
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.ConcurrencyConflict,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: null,
                    VerificationPassed: false,
                    Message: "Another RDPDeck instance is currently modifying Windows RDC history.",
                    ErrorDetail: ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.Failed,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: null,
                    VerificationPassed: false,
                    Message: "Could not acquire synchronization lock for Windows RDC history modification.",
                    ErrorDetail: ex.Message);
            }

            using (crossProcessLease)
            {
                return DeleteMatchingEntriesLocked(parsed.Endpoint, friendlyName);
            }
        }
    }

    private RdcHistoryDeleteResult DeleteMatchingEntriesLocked(ParsedEndpoint target, string? friendlyName)
    {
        // RDP-003: Refuse registry mutation whenever an active mstsc.exe process is detected.
        // Never terminate existing Remote Desktop sessions or processes.
        if (_processInspector?.IsMstscRunning() == true)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.RdcProcessRunning,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: false,
                Message: "Refused to modify Windows RDC history while Remote Desktop Connection (mstsc.exe) is running.",
                ErrorDetail: "Close all open Remote Desktop Connection windows and try again. RDPDeck never terminates active RDP sessions.");
        }

        // 1. Live enumerate MRU values right before deletion (never rely on cached MRU indices)
        IReadOnlyList<RdcMruRegistryValue> liveEntries;
        try
        {
            liveEntries = _registryStore.ReadMruValues();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.PermissionDenied,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: false,
                Message: "Permission denied while reading Windows RDC history.",
                ErrorDetail: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new RdcHistoryDeleteResult(
                Outcome: ex is PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException
                    ? RdcHistoryDeleteOutcome.TransactionalUnavailable
                    : RdcHistoryDeleteOutcome.Failed,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: false,
                Message: "Could not read Windows RDC history from the registry.",
                ErrorDetail: ex.Message);
        }

        var matches = RdcMruMatcher.FindMatches(liveEntries, target);
        if (matches.Count == 0)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.NothingToDelete,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: true,
                Message: "No matching entries were found in Windows RDC MRU history.");
        }

        if (matches.Count > RdcHistoryBackupValidator.MaxBackupEntries)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.BackupFailed,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: false,
                Message: "Aborted Windows RDC history removal because matching entries exceed the restorable backup limit.",
                ErrorDetail: $"Found {matches.Count} matching entries (maximum supported per backup: {RdcHistoryBackupValidator.MaxBackupEntries}).");
        }

        // 2. Write and round-trip verify local backup BEFORE modifying the Windows Registry
        var backupDoc = new RdcHistoryBackupDocument
        {
            SchemaVersion = RdcHistoryBackupDocument.CurrentSchemaVersion,
            BackupId = Guid.NewGuid().ToString("N"),
            DeletedAtUtc = _clock(),
            TargetEndpoint = target.EffectiveEndpoint,
            FriendlyName = string.IsNullOrWhiteSpace(friendlyName) ? null : friendlyName.Trim(),
            RegistryPath = _registryStore.DefaultKeyDisplayPath,
            Entries = matches.Select(m => new RdcHistoryBackupEntry
            {
                ValueName = m.ValueName,
                ValueKind = m.ValueKind,
                EndpointValue = m.RawValue
            }).ToList()
        };

        string backupPath;
        try
        {
            backupPath = _backupStore.CreateBackup(backupDoc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.BackupFailed,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: null,
                VerificationPassed: false,
                Message: "Aborted Windows RDC history removal because a verified local backup could not be created.",
                ErrorDetail: ex.Message);
        }

        // Re-check mstsc.exe immediately before registry writes
        if (_processInspector?.IsMstscRunning() == true)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.RdcProcessRunning,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Aborted Windows RDC history removal because Remote Desktop Connection (mstsc.exe) started before deletion.",
                ErrorDetail: "Close all Remote Desktop Connection windows and try again.");
        }

        // RDP-003: Prefer atomic Enlist-First transactional registry mutation whenever supported;
        // when requireTransactionalMutations is true (Windows production), FAIL CLOSED and never
        // fall back silently to non-transactional deletion!
        if (_registryStore is ITransactionalRdcMruRegistryStore txStore)
        {
            return ExecuteTransactionalDelete(txStore, target, matches, backupPath);
        }

        if (_requireTransactionalMutations)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.TransactionalUnavailable,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Refused to modify Windows RDC history because transactional registry support is unavailable.",
                ErrorDetail: "RDPDeck will not fall back silently to non-transactional registry deletion.");
        }

        // 3. Re-probe and validate each value immediately before deleting it (non-Windows mock test path only)
        var deleted = new List<RdcMruRegistryValue>();
        var failures = new List<RdcHistoryValueFailure>();
        var skippedChangedConcurrently = 0;
        var sawPermissionError = false;

        foreach (var candidate in matches)
        {
            if (!RdcMruMatcher.TryParseMruValueName(candidate.ValueName, out _))
            {
                continue;
            }

            try
            {
                var probe = _registryStore.ProbeMruSlot(candidate.ValueName);
                if (probe.State == RdcMruSlotState.Absent)
                {
                    // Entry was already removed concurrently
                    continue;
                }

                if (probe.State != RdcMruSlotState.SupportedValue || probe.Value is null)
                {
                    // Slot now holds an unsupported kind, blank string, or unreadable value — never delete it!
                    skippedChangedConcurrently++;
                    continue;
                }

                // Re-validate exact backed-up value name, raw string (ordinal), value kind, and target endpoint
                if (!string.Equals(probe.Value.ValueName, candidate.ValueName, StringComparison.Ordinal)
                    || !string.Equals(probe.Value.RawValue, candidate.RawValue, StringComparison.Ordinal)
                    || probe.Value.ValueKind != candidate.ValueKind
                    || !RdcMruMatcher.IsExactEndpointMatch(target, probe.Value.RawValue))
                {
                    skippedChangedConcurrently++;
                    continue;
                }

                _registryStore.DeleteMruValue(probe.Value.ValueName);
                deleted.Add(probe.Value);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
                sawPermissionError = true;
                failures.Add(new RdcHistoryValueFailure(candidate.ValueName, $"Permission denied: {ex.Message}"));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                failures.Add(new RdcHistoryValueFailure(candidate.ValueName, ex.Message));
            }
        }

        if (deleted.Count == 0 && failures.Count > 0)
        {
            var outcome = sawPermissionError ? RdcHistoryDeleteOutcome.PermissionDenied : RdcHistoryDeleteOutcome.Failed;
            return new RdcHistoryDeleteResult(
                Outcome: outcome,
                DeletedEntries: deleted,
                FailedEntries: failures,
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: sawPermissionError
                    ? "Permission denied while removing Windows RDC history entries."
                    : "Failed to remove Windows RDC history entries.",
                ErrorDetail: string.Join("; ", failures.Select(f => $"{f.ValueName}: {f.Error}")));
        }

        if (deleted.Count == 0 && failures.Count == 0)
        {
            if (skippedChangedConcurrently > 0)
            {
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.ConcurrencyConflict,
                    DeletedEntries: deleted,
                    FailedEntries: failures,
                    BackupFilePath: backupPath,
                    VerificationPassed: false,
                    Message: "The matching MRU entries changed concurrently before deletion, so no unrelated values were modified.");
            }

            return VerifyNothingRemainsResult(target, backupPath, "Matching MRU entries were already removed concurrently.");
        }

        // 4. Verify resulting registry state before reporting success
        bool verificationPassed;
        string? verificationError = null;
        try
        {
            var afterValues = _registryStore.ReadMruValues();
            var stillMatching = RdcMruMatcher.FindMatches(afterValues, target);
            var deletedNamesStillPresent = deleted
                .Where(d => afterValues.Any(v =>
                    string.Equals(v.ValueName, d.ValueName, StringComparison.OrdinalIgnoreCase)
                    && RdcMruMatcher.IsExactEndpointMatch(target, v.RawValue)))
                .Select(d => d.ValueName)
                .ToList();

            if (deletedNamesStillPresent.Count > 0)
            {
                verificationPassed = false;
                verificationError = $"Deleted MRU values still present after deletion: {string.Join(", ", deletedNamesStillPresent)}.";
            }
            else if (stillMatching.Count > 0 && failures.Count == 0)
            {
                verificationPassed = false;
                verificationError = $"Additional matching MRU values remain in registry ({string.Join(", ", stillMatching.Select(m => m.ValueName))}).";
            }
            else
            {
                verificationPassed = true;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            verificationPassed = false;
            verificationError = $"Could not verify registry state after deletion: {ex.Message}";
        }

        if (failures.Count > 0)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.PartialFailure,
                DeletedEntries: deleted,
                FailedEntries: failures,
                BackupFilePath: backupPath,
                VerificationPassed: verificationPassed,
                Message: $"Removed {deleted.Count} Windows RDC history entry(ies), but {failures.Count} failed.",
                ErrorDetail: string.Join("; ", failures.Select(f => $"{f.ValueName}: {f.Error}")));
        }

        if (!verificationPassed)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.VerificationFailed,
                DeletedEntries: deleted,
                FailedEntries: failures,
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Windows RDC history deletion could not be verified.",
                ErrorDetail: verificationError);
        }

        var entryWord = deleted.Count == 1 ? "entry" : "entries";
        return new RdcHistoryDeleteResult(
            Outcome: RdcHistoryDeleteOutcome.Succeeded,
            DeletedEntries: deleted,
            FailedEntries: [],
            BackupFilePath: backupPath,
            VerificationPassed: true,
            Message: $"Removed {deleted.Count} Windows RDC history {entryWord} (backup saved).");
    }

    private RdcHistoryDeleteResult ExecuteTransactionalDelete(
        ITransactionalRdcMruRegistryStore txStore,
        ParsedEndpoint target,
        IReadOnlyList<RdcMruRegistryValue> matches,
        string backupPath)
    {
        AtomicMruDeleteResult atomic;
        try
        {
            atomic = txStore.TryDeleteMatchingEntriesAtomically(target, matches);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            // Fail closed — NEVER fall back silently to non-transactional deletion!
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.TransactionalUnavailable,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Windows Transactional Registry (TxR) API is unavailable; removal aborted without modifying the registry.",
                ErrorDetail: ex.Message);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.PermissionDenied,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Permission denied while removing Windows RDC history entries transactionally.",
                ErrorDetail: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.Failed,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Failed to remove Windows RDC history entries transactionally.",
                ErrorDetail: ex.Message);
        }

        switch (atomic.Status)
        {
            case AtomicMruMutationStatus.Committed:
                break;

            case AtomicMruMutationStatus.NothingToDelete:
                // Recheck live registry before reporting completion: if the target moved to another
                // MRU slot, report ConcurrencyConflict (VerificationPassed = false) instead of false completion.
                return VerifyNothingRemainsResult(
                    target,
                    backupPath,
                    atomic.ErrorDetail ?? "Matching MRU entries were already removed concurrently.");

            case AtomicMruMutationStatus.ConflictDetected:
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.ConcurrencyConflict,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: backupPath,
                    VerificationPassed: false,
                    Message: "Aborted Windows RDC history removal because an external writer concurrently modified the registry key. No unrelated values were deleted.",
                    ErrorDetail: atomic.ErrorDetail);

            case AtomicMruMutationStatus.PermissionDenied:
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.PermissionDenied,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: backupPath,
                    VerificationPassed: false,
                    Message: "Permission denied while removing Windows RDC history entries transactionally.",
                    ErrorDetail: atomic.ErrorDetail);

            case AtomicMruMutationStatus.TransactionalUnavailable:
                // Fail closed — NEVER fall back silently to non-transactional deletion!
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.TransactionalUnavailable,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: backupPath,
                    VerificationPassed: false,
                    Message: "Windows Transactional Registry (TxR) is unavailable for this user hive; removal aborted without modifying the registry.",
                    ErrorDetail: atomic.ErrorDetail);

            default:
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.Failed,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: backupPath,
                    VerificationPassed: false,
                    Message: "Failed to remove Windows RDC history entries transactionally.",
                    ErrorDetail: atomic.ErrorDetail);
        }

        // Verify resulting registry state after atomic commit
        bool verificationPassed;
        string? verificationError = null;
        try
        {
            var afterValues = _registryStore.ReadMruValues();
            var stillMatching = RdcMruMatcher.FindMatches(afterValues, target);
            var deletedStillPresent = atomic.DeletedEntries
                .Where(d => afterValues.Any(v =>
                    string.Equals(v.ValueName, d.ValueName, StringComparison.OrdinalIgnoreCase)
                    && RdcMruMatcher.IsExactEndpointMatch(target, v.RawValue)))
                .Select(d => d.ValueName)
                .ToList();

            if (deletedStillPresent.Count > 0)
            {
                verificationPassed = false;
                verificationError = $"Deleted MRU values still present after transactional commit: {string.Join(", ", deletedStillPresent)}.";
            }
            else if (stillMatching.Count > 0)
            {
                verificationPassed = false;
                verificationError = $"Additional matching MRU values remain in registry ({string.Join(", ", stillMatching.Select(m => m.ValueName))}).";
            }
            else
            {
                verificationPassed = true;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            verificationPassed = false;
            verificationError = $"Could not verify registry state after transactional commit: {ex.Message}";
        }

        if (!verificationPassed)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.VerificationFailed,
                DeletedEntries: atomic.DeletedEntries,
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Windows RDC history deletion could not be verified after transactional commit.",
                ErrorDetail: verificationError);
        }

        var word = atomic.DeletedEntries.Count == 1 ? "entry" : "entries";
        return new RdcHistoryDeleteResult(
            Outcome: RdcHistoryDeleteOutcome.Succeeded,
            DeletedEntries: atomic.DeletedEntries,
            FailedEntries: [],
            BackupFilePath: backupPath,
            VerificationPassed: true,
            Message: $"Atomically removed {atomic.DeletedEntries.Count} Windows RDC history {word} (backup saved).");
    }

    private RdcHistoryDeleteResult VerifyNothingRemainsResult(
        ParsedEndpoint target,
        string backupPath,
        string nothingToDeleteMessage)
    {
        try
        {
            var liveAfter = _registryStore.ReadMruValues();
            var remainingMatches = RdcMruMatcher.FindMatches(liveAfter, target);
            if (remainingMatches.Count > 0)
            {
                var slots = string.Join(", ", remainingMatches.Select(m => m.ValueName));
                return new RdcHistoryDeleteResult(
                    Outcome: RdcHistoryDeleteOutcome.ConcurrencyConflict,
                    DeletedEntries: [],
                    FailedEntries: [],
                    BackupFilePath: backupPath,
                    VerificationPassed: false,
                    Message: $"Matching Windows RDC history entry moved to different MRU slot(s) ({slots}) while removal was in progress. Retry removal.",
                    ErrorDetail: $"Staged slot(s) disappeared before deletion, but matching entry(ies) remain in {slots}.");
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException or ObjectDisposedException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.VerificationFailed,
                DeletedEntries: [],
                FailedEntries: [],
                BackupFilePath: backupPath,
                VerificationPassed: false,
                Message: "Could not verify that matching Windows RDC history entries were removed.",
                ErrorDetail: ex.Message);
        }

        return new RdcHistoryDeleteResult(
            Outcome: RdcHistoryDeleteOutcome.NothingToDelete,
            DeletedEntries: [],
            FailedEntries: [],
            BackupFilePath: backupPath,
            VerificationPassed: true,
            Message: nothingToDeleteMessage);
    }

    public RdcHistoryRestoreResult RestoreBackup(RdcHistoryBackupDocument backup)
    {
        ArgumentNullException.ThrowIfNull(backup);

        // RDP-007/H-003: Always validate backup structural integrity at restore boundary
        var (backupValid, backupError) = RdcHistoryBackupValidator.Validate(backup);
        if (!backupValid)
        {
            return new RdcHistoryRestoreResult(
                0,
                0,
                [],
                [backupError ?? "Backup document failed structural validation."],
                "Cannot restore Windows RDC history: backup validation failed.");
        }

        lock (_inProcessLock)
        {
            IDisposable? crossProcessLease = null;
            try
            {
                crossProcessLease = _crossProcessLockFactory?.Invoke();
            }
            catch (TimeoutException ex)
            {
                return new RdcHistoryRestoreResult(
                    0,
                    0,
                    [],
                    [$"Another RDPDeck instance is currently modifying Windows RDC history: {ex.Message}"],
                    "Could not restore Windows RDC history because another RDPDeck operation is in progress.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new RdcHistoryRestoreResult(
                    0,
                    0,
                    [],
                    [$"Could not acquire history synchronization lock: {ex.Message}"],
                    "Could not restore Windows RDC history.");
            }

            using (crossProcessLease)
            {
                return RestoreBackupLocked(backup);
            }
        }
    }

    private RdcHistoryRestoreResult RestoreBackupLocked(RdcHistoryBackupDocument backup)
    {
        // RDP-003: Refuse registry restoration while mstsc.exe is running
        if (_processInspector?.IsMstscRunning() == true)
        {
            return new RdcHistoryRestoreResult(
                0,
                0,
                [],
                ["Remote Desktop Connection (mstsc.exe) is currently running. Close it before restoring Windows RDC history."],
                "Refused to restore Windows RDC history while Remote Desktop Connection is open.");
        }

        // RDP-003: Use atomic Enlist-First transactional restoration when available;
        // fail closed if transactional support is required and unavailable.
        var txStore = _registryStore as ITransactionalRdcMruRegistryStore;
        if (txStore is null && _requireTransactionalMutations)
        {
            return new RdcHistoryRestoreResult(
                0,
                0,
                [],
                ["Windows Transactional Registry (TxR) is unavailable; restoration aborted without modifying the registry."],
                "Refused to restore Windows RDC history because transactional registry support is unavailable.");
        }

        var restored = 0;
        var skippedIdentical = 0;
        var conflicts = new List<RdcHistoryRestoreConflict>();
        var errors = new List<string>();

        foreach (var entry in backup.Entries)
        {
            var parsed = EndpointParser.TryParse(entry.EndpointValue);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                errors.Add($"Skipped invalid endpoint value in '{entry.ValueName}'.");
                continue;
            }

            if (txStore is not null)
            {
                AtomicMruRestoreResult atomic;
                try
                {
                    atomic = txStore.TryRestoreEntryIfAbsentAtomically(entry, parsed.Endpoint);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
                {
                    errors.Add($"Windows Transactional Registry API is unavailable while restoring '{entry.ValueName}': {ex.Message}");
                    break;
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
                {
                    errors.Add($"Permission denied restoring '{entry.ValueName}': {ex.Message}");
                    continue;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                {
                    errors.Add($"Failed to restore '{entry.ValueName}': {ex.Message}");
                    continue;
                }

                switch (atomic.Status)
                {
                    case AtomicMruMutationStatus.Committed:
                        restored++;
                        break;
                    case AtomicMruMutationStatus.AlreadyIdentical:
                        skippedIdentical++;
                        break;
                    case AtomicMruMutationStatus.ConflictDetected:
                        if (atomic.Conflict is not null)
                        {
                            conflicts.Add(atomic.Conflict);
                        }
                        else
                        {
                            conflicts.Add(new RdcHistoryRestoreConflict(
                                entry.ValueName,
                                entry.EndpointValue,
                                atomic.ErrorDetail ?? "[Concurrent external modification detected; slot preserved]"));
                        }
                        break;
                    case AtomicMruMutationStatus.PermissionDenied:
                        errors.Add($"Permission denied restoring '{entry.ValueName}': {atomic.ErrorDetail}");
                        break;
                    case AtomicMruMutationStatus.TransactionalUnavailable:
                        errors.Add($"Windows Transactional Registry unavailable while restoring '{entry.ValueName}': {atomic.ErrorDetail}");
                        break;
                    default:
                        errors.Add($"Failed to restore '{entry.ValueName}': {atomic.ErrorDetail ?? "unknown error"}");
                        break;
                }
                continue;
            }

            try
            {
                // RDP-004: Explicitly distinguish absent vs supported vs unsupported-kind vs blank/unreadable
                var probe = _registryStore.ProbeMruSlot(entry.ValueName);

                switch (probe.State)
                {
                    case RdcMruSlotState.SupportedValue when probe.Value is not null:
                        if (string.Equals(probe.Value.RawValue, entry.EndpointValue, StringComparison.Ordinal)
                            && probe.Value.ValueKind == entry.ValueKind)
                        {
                            skippedIdentical++;
                            continue;
                        }

                        conflicts.Add(new RdcHistoryRestoreConflict(
                            ValueName: entry.ValueName,
                            BackupEndpointValue: entry.EndpointValue,
                            ExistingEndpointValue: probe.Value.RawValue));
                        continue;

                    case RdcMruSlotState.UnsupportedValueKind:
                        // Never overwrite an existing non-string registry value (DWORD, Binary, MultiString, etc.)!
                        conflicts.Add(new RdcHistoryRestoreConflict(
                            ValueName: entry.ValueName,
                            BackupEndpointValue: entry.EndpointValue,
                            ExistingEndpointValue: $"[Existing {probe.RawKindDescription ?? "unsupported"} registry value]"));
                        continue;

                    case RdcMruSlotState.BlankOrMalformedValue:
                        // Never overwrite an existing empty, whitespace, or malformed registry value!
                        conflicts.Add(new RdcHistoryRestoreConflict(
                            ValueName: entry.ValueName,
                            BackupEndpointValue: entry.EndpointValue,
                            ExistingEndpointValue: probe.Detail ?? "[Existing blank or malformed registry value]"));
                        continue;

                    case RdcMruSlotState.Unreadable:
                        errors.Add($"Could not safely inspect existing slot '{entry.ValueName}': {probe.Detail ?? "unreadable"}.");
                        continue;

                    case RdcMruSlotState.Absent:
                        break;

                    default:
                        errors.Add($"Skipped slot '{entry.ValueName}' due to unexpected probe state.");
                        continue;
                }

                _registryStore.WriteMruValue(entry.ValueName, entry.ValueKind, entry.EndpointValue);

                // Verify value was written accurately
                var verify = _registryStore.ProbeMruSlot(entry.ValueName);
                if (verify.State != RdcMruSlotState.SupportedValue
                    || verify.Value is null
                    || !string.Equals(verify.Value.RawValue, entry.EndpointValue, StringComparison.Ordinal))
                {
                    errors.Add($"Could not verify restored value '{entry.ValueName}'.");
                }
                else
                {
                    restored++;
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
                errors.Add($"Permission denied restoring '{entry.ValueName}': {ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                errors.Add($"Failed to restore '{entry.ValueName}': {ex.Message}");
            }
        }

        var parts = new List<string>();
        if (restored > 0) parts.Add($"{restored} restored");
        if (skippedIdentical > 0) parts.Add($"{skippedIdentical} already present");
        if (conflicts.Count > 0) parts.Add($"{conflicts.Count} skipped due to conflict");
        if (errors.Count > 0) parts.Add($"{errors.Count} failed");

        var summary = parts.Count > 0
            ? $"Windows RDC history restore complete: {string.Join(", ", parts)}."
            : "No entries were restored.";

        return new RdcHistoryRestoreResult(restored, skippedIdentical, conflicts, errors, summary);
    }
}
