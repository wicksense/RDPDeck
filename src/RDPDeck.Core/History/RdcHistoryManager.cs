using System.Security;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.History;

/// <summary>
/// Orchestrates safe, backed-up, post-verified deletion and conflict-safe restoration
/// of individual Windows RDC MRU values under HKCU\Software\Microsoft\Terminal Server Client\Default.
/// </summary>
public sealed class RdcHistoryManager
{
    private readonly IRdcMruRegistryStore _registryStore;
    private readonly IRdcHistoryBackupStore _backupStore;
    private readonly Func<DateTimeOffset> _clock;

    public RdcHistoryManager(
        IRdcMruRegistryStore registryStore,
        IRdcHistoryBackupStore backupStore,
        Func<DateTimeOffset>? clock = null)
    {
        _registryStore = registryStore ?? throw new ArgumentNullException(nameof(registryStore));
        _backupStore = backupStore ?? throw new ArgumentNullException(nameof(backupStore));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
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
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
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

        var target = parsed.Endpoint;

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
        catch (IOException ex)
        {
            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.Failed,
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

        // 2. Write local backup BEFORE modifying the Windows Registry; abort immediately if backup fails
        var backupDoc = new RdcHistoryBackupDocument
        {
            SchemaVersion = RdcHistoryBackupDocument.CurrentSchemaVersion,
            BackupId = Guid.NewGuid().ToString("N"),
            DeletedAtUtc = _clock(),
            TargetEndpoint = target.OriginalEndpoint,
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
                Message: "Aborted Windows RDC history removal because the local backup could not be created.",
                ErrorDetail: ex.Message);
        }

        // 3. Re-read and validate each value immediately before deleting it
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
                var currentValue = _registryStore.ReadSingleMruValue(candidate.ValueName);
                if (currentValue is null)
                {
                    // Entry was already removed concurrently
                    continue;
                }

                // Re-validate value immediately prior to deletion to prevent deleting an unrelated
                // value if mstsc.exe concurrently modified this MRU slot.
                if (!RdcMruMatcher.IsExactEndpointMatch(target, currentValue.RawValue))
                {
                    skippedChangedConcurrently++;
                    continue;
                }

                _registryStore.DeleteMruValue(currentValue.ValueName);
                deleted.Add(currentValue);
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
            var detail = skippedChangedConcurrently > 0
                ? "The matching MRU entries changed concurrently before deletion, so no unrelated values were modified."
                : "Matching MRU entries were already removed concurrently.";

            return new RdcHistoryDeleteResult(
                Outcome: RdcHistoryDeleteOutcome.NothingToDelete,
                DeletedEntries: deleted,
                FailedEntries: failures,
                BackupFilePath: backupPath,
                VerificationPassed: true,
                Message: detail);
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

    public RdcHistoryRestoreResult RestoreBackup(RdcHistoryBackupDocument backup)
    {
        ArgumentNullException.ThrowIfNull(backup);

        var restored = 0;
        var skippedIdentical = 0;
        var conflicts = new List<RdcHistoryRestoreConflict>();
        var errors = new List<string>();

        foreach (var entry in backup.Entries)
        {
            if (!RdcMruMatcher.TryParseMruValueName(entry.ValueName, out _))
            {
                errors.Add($"Skipped invalid registry value name '{entry.ValueName}'.");
                continue;
            }

            var parsed = EndpointParser.TryParse(entry.EndpointValue);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                errors.Add($"Skipped invalid endpoint value in '{entry.ValueName}'.");
                continue;
            }

            try
            {
                var existing = _registryStore.ReadSingleMruValue(entry.ValueName);
                if (existing is not null)
                {
                    if (RdcMruMatcher.IsExactEndpointMatch(parsed.Endpoint, existing.RawValue))
                    {
                        skippedIdentical++;
                        continue;
                    }

                    // Never overwrite unrelated existing MRU values!
                    conflicts.Add(new RdcHistoryRestoreConflict(
                        ValueName: entry.ValueName,
                        BackupEndpointValue: entry.EndpointValue,
                        ExistingEndpointValue: existing.RawValue));
                    continue;
                }

                _registryStore.WriteMruValue(entry.ValueName, entry.ValueKind, entry.EndpointValue);

                // Verify value was written accurately
                var verify = _registryStore.ReadSingleMruValue(entry.ValueName);
                if (verify is null || !string.Equals(verify.RawValue, entry.EndpointValue, StringComparison.Ordinal))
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
