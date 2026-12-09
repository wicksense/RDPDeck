using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.Discovery;

public sealed record RawMruEntry(int Index, string RawEndpoint);

public sealed record RawServerEntry(string RawEndpoint, string? UsernameHint);

public sealed record RawRdcHistorySnapshot(
    IReadOnlyList<RawMruEntry> MruEntries,
    IReadOnlyList<RawServerEntry> ServerEntries)
{
    public static RawRdcHistorySnapshot Empty { get; } = new([], []);
}

public interface IRdcRegistryReader
{
    RawRdcHistorySnapshot ReadCurrentUserHistory();
}

public sealed record DiscoveredConnection(
    ParsedEndpoint Endpoint,
    string? UsernameHint,
    int? MruOrder,
    bool FromServersKey);

public sealed record DiscoveryParseResult(
    IReadOnlyList<DiscoveredConnection> Connections,
    int SkippedInvalidCount,
    IReadOnlyList<string> Warnings);

public sealed record DiscoveryMergeResult(
    int AddedCount,
    int UpdatedCount,
    int SkippedInvalidCount,
    int SkippedHiddenCount,
    IReadOnlyList<string> Warnings,
    int SkippedExcludedCount = 0);

public sealed class RdcDiscoveryService
{
    public DiscoveryParseResult ParseAndDeduplicate(RawRdcHistorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var byKey = new Dictionary<string, DiscoveredConnection>(StringComparer.Ordinal);
        var order = new List<string>();
        var warnings = new List<string>();
        var skippedInvalid = 0;

        // 1. Process MRU entries in MRU index order (MRU0 = most recent)
        foreach (var mru in snapshot.MruEntries.OrderBy(m => m.Index))
        {
            var parsed = EndpointParser.TryParse(mru.RawEndpoint);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                skippedInvalid++;
                warnings.Add($"Skipped invalid MRU{mru.Index} registry entry.");
                continue;
            }

            var key = parsed.Endpoint.NormalizedKey;
            if (!byKey.ContainsKey(key))
            {
                byKey[key] = new DiscoveredConnection(
                    Endpoint: parsed.Endpoint,
                    UsernameHint: null,
                    MruOrder: mru.Index,
                    FromServersKey: false);
                order.Add(key);
            }
        }

        // 2. Process Servers subkeys and enrich matching MRU entries with UsernameHint
        foreach (var server in snapshot.ServerEntries)
        {
            var parsed = EndpointParser.TryParse(server.RawEndpoint);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                skippedInvalid++;
                warnings.Add("Skipped invalid Servers registry entry.");
                continue;
            }

            string? sanitizedUsername = null;
            if (!string.IsNullOrWhiteSpace(server.UsernameHint))
            {
                var trimmedUser = server.UsernameHint.Trim();
                var userCheck = EndpointParser.ValidateUsernameHint(trimmedUser);
                if (userCheck.IsValid)
                {
                    sanitizedUsername = trimmedUser;
                }
                else
                {
                    warnings.Add("Ignored invalid UsernameHint in Servers registry entry.");
                }
            }

            var key = parsed.Endpoint.NormalizedKey;
            if (byKey.TryGetValue(key, out var existing))
            {
                // Keep original MRU endpoint representation, attach username hint if missing
                byKey[key] = existing with
                {
                    UsernameHint = existing.UsernameHint ?? sanitizedUsername,
                    FromServersKey = true
                };
            }
            else
            {
                byKey[key] = new DiscoveredConnection(
                    Endpoint: parsed.Endpoint,
                    UsernameHint: sanitizedUsername,
                    MruOrder: null,
                    FromServersKey: true);
                order.Add(key);
            }
        }

        var results = order.Select(k => byKey[k]).ToList();
        return new DiscoveryParseResult(results, skippedInvalid, warnings);
    }

    public DiscoveryMergeResult MergeIntoConfig(RdpDeckConfig config, RawRdcHistorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(snapshot);

        var parsedResult = ParseAndDeduplicate(snapshot);
        var hiddenKeySet = new HashSet<string>(config.HiddenDiscoveredKeys, StringComparer.Ordinal);
        var deletedExclusionKeySet = new HashSet<string>(
            config.DeletedDiscoveredExclusions
                .Select(e => e.NormalizedKey)
                .Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.Ordinal);

        // Index existing discovered connections strictly by authoritative parsed endpoint (FU-005)
        var existingDiscovered = new Dictionary<string, ConnectionProfile>(StringComparer.Ordinal);
        foreach (var conn in config.Connections.Where(c => c.Source == ConnectionSource.Discovered))
        {
            var reparse = EndpointParser.TryParse(conn.OriginalEndpoint, conn.Port);
            if (!reparse.IsValid || reparse.Endpoint is null)
            {
                continue;
            }

            var key = reparse.Endpoint.NormalizedKey;
            conn.DiscoveredKey = key;

            if (!existingDiscovered.ContainsKey(key))
            {
                existingDiscovered[key] = conn;
            }
        }

        var nextSortOrder = config.Connections.Count == 0
            ? 0
            : config.Connections.Max(c => c.SortOrder) + 1;

        var added = 0;
        var updated = 0;
        var skippedHidden = 0;
        var skippedExcluded = 0;
        var warnings = parsedResult.Warnings.ToList();
        var hitLimitWarning = false;

        foreach (var discovered in parsedResult.Connections)
        {
            var key = discovered.Endpoint.NormalizedKey;

            if (deletedExclusionKeySet.Contains(key))
            {
                skippedExcluded++;
                continue;
            }

            if (existingDiscovered.TryGetValue(key, out var existing))
            {
                if (existing.IsHidden || hiddenKeySet.Contains(key))
                {
                    existing.IsHidden = true;
                    skippedHidden++;
                    continue;
                }

                // Preserve ALL user-customized metadata!
                // Only update UsernameHint if the user has not customized it and the registry now provides one.
                var changed = false;
                if (!string.IsNullOrWhiteSpace(discovered.UsernameHint))
                {
                    var userHadCustomizedUsername =
                        !string.IsNullOrWhiteSpace(existing.UsernameHint)
                        && !string.Equals(existing.UsernameHint, existing.DiscoveredUsernameHint, StringComparison.Ordinal);

                    if (!userHadCustomizedUsername && !string.Equals(existing.UsernameHint, discovered.UsernameHint, StringComparison.Ordinal))
                    {
                        existing.UsernameHint = discovered.UsernameHint;
                        changed = true;
                    }

                    if (!string.Equals(existing.DiscoveredUsernameHint, discovered.UsernameHint, StringComparison.Ordinal))
                    {
                        existing.DiscoveredUsernameHint = discovered.UsernameHint;
                    }
                }

                if (changed)
                {
                    updated++;
                }

                continue;
            }

            if (hiddenKeySet.Contains(key))
            {
                skippedHidden++;
                continue;
            }

            // FU-003: Never allow automatic discovery to exceed MaxConnections and break future config loads
            if (config.Connections.Count >= ConfigValidator.MaxConnections)
            {
                if (!hitLimitWarning)
                {
                    warnings.Add($"Reached maximum connection limit ({ConfigValidator.MaxConnections}); additional discovered entries were skipped.");
                    hitLimitWarning = true;
                }
                continue;
            }

            var profile = new ConnectionProfile
            {
                Id = Services.ConnectionManager.GenerateUniqueConnectionId(config),
                FriendlyName = discovered.Endpoint.Host,
                OriginalEndpoint = discovered.Endpoint.OriginalEndpoint,
                Host = discovered.Endpoint.Host,
                Port = discovered.Endpoint.Port,
                UsernameHint = discovered.UsernameHint,
                DiscoveredUsernameHint = discovered.UsernameHint,
                Source = ConnectionSource.Discovered,
                DiscoveredKey = key,
                IconKey = "computer",
                SortOrder = nextSortOrder++
            };

            config.Connections.Add(profile);
            existingDiscovered[key] = profile;
            added++;
        }

        return new DiscoveryMergeResult(
            AddedCount: added,
            UpdatedCount: updated,
            SkippedInvalidCount: parsedResult.SkippedInvalidCount,
            SkippedHiddenCount: skippedHidden,
            Warnings: warnings,
            SkippedExcludedCount: skippedExcluded);
    }
}
