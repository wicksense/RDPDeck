using System.Text.Json;

namespace RDPDeck.Core.Storage;

public sealed record LegacyPendingJournalNotice(
    bool Exists,
    int? ParsedRecordCount,
    string FilePath,
    string? WarningMessage);

/// <summary>
/// Read-only detector for legacy pending-exclusions.json files created by earlier development builds
/// before Windows RDC history removal and RDPDeck local profile deletion were decoupled.
///
/// Security invariants:
/// - Never modifies, renames, or deletes the legacy journal file.
/// - Never replays stale records or deletes/excludes connection profiles automatically.
/// - Surfaces an explicit warning so unresolved records from earlier dev builds are never silently discarded.
/// </summary>
public static class LegacyPendingExclusionInspector
{
    public const string LegacyFileName = "pending-exclusions.json";
    public const int MaxLegacyJournalBytes = 64 * 1024;

    public static LegacyPendingJournalNotice Inspect(string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);

        var filePath = Path.Combine(configDirectory, LegacyFileName);
        var read = BoundedFileReader.ReadAllUtf8Text(filePath, MaxLegacyJournalBytes);
        if (read.FileNotFound)
        {
            return new LegacyPendingJournalNotice(false, null, filePath, null);
        }

        if (!read.Success || read.Text is null)
        {
            return new LegacyPendingJournalNotice(
                Exists: true,
                ParsedRecordCount: null,
                FilePath: filePath,
                WarningMessage:
                    $"Found a legacy '{LegacyFileName}' file from an earlier development build that could not be parsed. " +
                    "It was preserved untouched and no connections were automatically removed; review or delete the legacy file manually.");
        }

        int? recordCount = null;
        try
        {
            using var doc = JsonDocument.Parse(read.Text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("pendingExclusions", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
            {
                recordCount = arr.GetArrayLength();
            }
        }
        catch (JsonException)
        {
            recordCount = null;
        }

        var countText = recordCount.HasValue
            ? $" ({recordCount.Value} record(s))"
            : string.Empty;

        return new LegacyPendingJournalNotice(
            Exists: true,
            ParsedRecordCount: recordCount,
            FilePath: filePath,
            WarningMessage:
                $"Found a legacy '{LegacyFileName}' file from an earlier development build{countText}. " +
                "It was preserved untouched and no connections were automatically removed; use 'Delete from RDPDeck' manually for any unwanted tiles and remove the legacy file once reviewed.");
    }
}
