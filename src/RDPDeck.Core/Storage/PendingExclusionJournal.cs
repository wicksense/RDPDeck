using System.Text;
using System.Text.Json;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.Storage;

public sealed class PendingExclusionRecord
{
    public string? ProfileId { get; set; }
    public string NormalizedKey { get; set; } = string.Empty;
    public string OriginalEndpoint { get; set; } = string.Empty;
    public string? FriendlyName { get; set; }
    public string? BackupFilePath { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PendingExclusionJournalDocument
{
    public const int CurrentSchemaVersion = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<PendingExclusionRecord> PendingExclusions { get; set; } = [];
}

/// <summary>
/// Small durable operation journal (%LOCALAPPDATA%\RDPDeck\pending-exclusions.json) used to
/// recover local discovery exclusions if config.json persistence fails or the app is interrupted
/// right after a Windows RDC MRU removal (RDP-005).
/// </summary>
public sealed class PendingExclusionJournal
{
    public const string DefaultFileName = "pending-exclusions.json";
    public const int MaxJournalBytes = 64 * 1024; // 64 KiB
    public const int MaxJournalEntries = 200;

    public string JournalFilePath { get; }
    public string DirectoryPath { get; }

    public PendingExclusionJournal(string? configDirectory = null)
    {
        DirectoryPath = string.IsNullOrWhiteSpace(configDirectory)
            ? ConfigStore.GetDefaultConfigDirectory()
            : configDirectory;
        JournalFilePath = Path.Combine(DirectoryPath, DefaultFileName);
    }

    public IReadOnlyList<PendingExclusionRecord> LoadPending()
    {
        var read = BoundedFileReader.ReadAllUtf8Text(JournalFilePath, MaxJournalBytes);
        if (!read.Success || read.Text is null)
        {
            return [];
        }

        try
        {
            var doc = JsonSerializer.Deserialize<PendingExclusionJournalDocument>(read.Text, ConfigStore.JsonOptions);
            if (doc is null
                || doc.SchemaVersion <= 0
                || doc.SchemaVersion > PendingExclusionJournalDocument.CurrentSchemaVersion
                || doc.PendingExclusions is null)
            {
                return [];
            }

            var valid = new List<PendingExclusionRecord>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in doc.PendingExclusions.Take(MaxJournalEntries))
            {
                if (item is null || string.IsNullOrWhiteSpace(item.OriginalEndpoint))
                {
                    continue;
                }

                var parsed = EndpointParser.TryParse(item.OriginalEndpoint);
                if (!parsed.IsValid || parsed.Endpoint is null)
                {
                    continue;
                }

                item.NormalizedKey = parsed.Endpoint.NormalizedKey;
                item.OriginalEndpoint = parsed.Endpoint.EffectiveEndpoint;
                if (seenKeys.Add(item.NormalizedKey))
                {
                    valid.Add(item);
                }
            }

            return valid;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public bool TryAppend(PendingExclusionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var parsed = EndpointParser.TryParse(record.OriginalEndpoint);
        if (!parsed.IsValid || parsed.Endpoint is null)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var existing = LoadPending().ToList();
            var normalizedKey = parsed.Endpoint.NormalizedKey;
            existing.RemoveAll(r => string.Equals(r.NormalizedKey, normalizedKey, StringComparison.Ordinal));
            existing.Add(new PendingExclusionRecord
            {
                ProfileId = record.ProfileId,
                NormalizedKey = normalizedKey,
                OriginalEndpoint = parsed.Endpoint.EffectiveEndpoint,
                FriendlyName = record.FriendlyName,
                BackupFilePath = record.BackupFilePath,
                RecordedAtUtc = record.RecordedAtUtc
            });

            if (existing.Count > MaxJournalEntries)
            {
                existing = existing.Skip(existing.Count - MaxJournalEntries).ToList();
            }

            var doc = new PendingExclusionJournalDocument
            {
                SchemaVersion = PendingExclusionJournalDocument.CurrentSchemaVersion,
                PendingExclusions = existing
            };

            var json = JsonSerializer.Serialize(doc, ConfigStore.JsonOptions);
            if (Encoding.UTF8.GetByteCount(json) > MaxJournalBytes)
            {
                return false;
            }

            var tempPath = Path.Combine(DirectoryPath, $"{DefaultFileName}.tmp.{Guid.NewGuid():N}");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, JournalFilePath, overwrite: true);
                return true;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* ignore */ }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public bool TryClear()
    {
        try
        {
            if (File.Exists(JournalFilePath))
            {
                File.Delete(JournalFilePath);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
