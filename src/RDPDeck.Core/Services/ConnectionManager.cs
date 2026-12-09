using RDPDeck.Core.Discovery;
using RDPDeck.Core.Icons;
using RDPDeck.Core.Models;
using RDPDeck.Core.Storage;
using RDPDeck.Core.Validation;

namespace RDPDeck.Core.Services;

public sealed record OperationResult(bool Success, string? ErrorMessage = null)
{
    public static OperationResult Ok { get; } = new(true);
    public static OperationResult Fail(string error) => new(false, error);
}

public sealed class ConnectionManager
{
    public static OperationResult AddManualConnection(
        RdpDeckConfig config,
        string rawEndpoint,
        int? explicitPort,
        string? friendlyName,
        string? usernameHint,
        string? description,
        string? groupId,
        bool isFavorite,
        string? iconKey,
        RdpConnectionOptions? options,
        out ConnectionProfile? created)
    {
        created = null;
        ArgumentNullException.ThrowIfNull(config);

        if (config.Connections.Count >= ConfigValidator.MaxConnections)
        {
            return OperationResult.Fail($"Cannot add connection: maximum limit of {ConfigValidator.MaxConnections} connections reached.");
        }

        var parsed = EndpointParser.TryParse(rawEndpoint, explicitPort);
        if (!parsed.IsValid || parsed.Endpoint is null)
        {
            return OperationResult.Fail(parsed.ErrorMessage!);
        }

        var validation = ValidateProfileFields(usernameHint, options);
        if (!validation.Success)
        {
            return validation;
        }

        var nextOrder = config.Connections.Count == 0 ? 0 : config.Connections.Max(c => c.SortOrder) + 1;
        var profile = new ConnectionProfile
        {
            Id = GenerateUniqueConnectionId(config),
            FriendlyName = string.IsNullOrWhiteSpace(friendlyName) ? parsed.Endpoint.Host : friendlyName.Trim(),
            OriginalEndpoint = parsed.Endpoint.OriginalEndpoint,
            Host = parsed.Endpoint.Host,
            Port = parsed.Endpoint.Port,
            UsernameHint = string.IsNullOrWhiteSpace(usernameHint) ? null : usernameHint.Trim(),
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            GroupId = ValidateGroupId(config, groupId),
            IsFavorite = isFavorite,
            IconKey = string.IsNullOrWhiteSpace(iconKey) ? BuiltInIcons.DefaultIconKey : iconKey,
            Source = ConnectionSource.Manual,
            SortOrder = nextOrder,
            RdpOptions = options?.Clone() ?? new RdpConnectionOptions()
        };

        config.Connections.Add(profile);
        created = profile;
        return OperationResult.Ok;
    }

    public static OperationResult UpdateConnection(
        RdpDeckConfig config,
        string connectionId,
        string? rawEndpoint,
        int? explicitPort,
        string? friendlyName,
        string? usernameHint,
        string? description,
        string? groupId,
        bool isFavorite,
        string? iconKey,
        RdpConnectionOptions? options)
    {
        ArgumentNullException.ThrowIfNull(config);

        var target = FindUniqueConnectionById(config, connectionId, out var lookupError);
        if (target is null)
        {
            return OperationResult.Fail(lookupError ?? "Connection not found.");
        }

        var validation = ValidateProfileFields(usernameHint, options);
        if (!validation.Success)
        {
            return validation;
        }

        // Only manually created or imported connections allow editing endpoints.
        // Discovered connections preserve their discovered endpoint from Windows RDC history.
        if (target.Source != ConnectionSource.Discovered && !string.IsNullOrWhiteSpace(rawEndpoint))
        {
            var parsed = EndpointParser.TryParse(rawEndpoint, explicitPort);
            if (!parsed.IsValid || parsed.Endpoint is null)
            {
                return OperationResult.Fail(parsed.ErrorMessage!);
            }

            target.OriginalEndpoint = parsed.Endpoint.OriginalEndpoint;
            target.Host = parsed.Endpoint.Host;
            target.Port = parsed.Endpoint.Port;
        }

        target.FriendlyName = string.IsNullOrWhiteSpace(friendlyName) ? target.Host : friendlyName.Trim();
        target.UsernameHint = string.IsNullOrWhiteSpace(usernameHint) ? null : usernameHint.Trim();
        target.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        target.GroupId = ValidateGroupId(config, groupId);
        target.IsFavorite = isFavorite;
        target.IconKey = string.IsNullOrWhiteSpace(iconKey) ? BuiltInIcons.DefaultIconKey : iconKey;
        target.RdpOptions = options?.Clone() ?? new RdpConnectionOptions();

        return OperationResult.Ok;
    }

    public static ConnectionProfile? DuplicateConnection(RdpDeckConfig config, string connectionId)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.Connections.Count >= ConfigValidator.MaxConnections)
        {
            return null;
        }

        var original = FindUniqueConnectionById(config, connectionId, out _);
        if (original is null)
        {
            return null;
        }

        var nextOrder = config.Connections.Count == 0 ? 0 : config.Connections.Max(c => c.SortOrder) + 1;
        var duplicate = original.Clone();
        duplicate.Id = GenerateUniqueConnectionId(config);
        duplicate.FriendlyName = $"{original.DisplayTitle} (Copy)";
        // Duplicated connections become independent manual profiles so multiple profiles
        // for the same endpoint can coexist and be edited freely without registry deduplication.
        duplicate.Source = ConnectionSource.Manual;
        duplicate.DiscoveredKey = null;
        duplicate.DiscoveredUsernameHint = null;
        duplicate.IsHidden = false;
        duplicate.LastLaunchedUtc = null;
        duplicate.SortOrder = nextOrder;

        config.Connections.Add(duplicate);
        return duplicate;
    }

    public static bool HideConnection(RdpDeckConfig config, string connectionId)
    {
        ArgumentNullException.ThrowIfNull(config);

        var conn = FindUniqueConnectionById(config, connectionId, out _);
        return conn is not null && HideConnection(config, conn);
    }

    public static bool HideConnection(RdpDeckConfig config, ConnectionProfile targetProfile)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(targetProfile);

        var index = FindExactProfileIndex(config, targetProfile);
        if (index < 0)
        {
            return false;
        }

        var conn = config.Connections[index];
        string? authHiddenKey = null;
        if (conn.Source == ConnectionSource.Discovered)
        {
            var parsed = EndpointParser.TryParse(conn.OriginalEndpoint, conn.Port);
            if (parsed.IsValid && parsed.Endpoint is not null)
            {
                authHiddenKey = parsed.Endpoint.NormalizedKey;
                conn.DiscoveredKey = authHiddenKey;
            }
        }

        if (!string.IsNullOrWhiteSpace(authHiddenKey)
            && !config.HiddenDiscoveredKeys.Contains(authHiddenKey, StringComparer.Ordinal))
        {
            if (config.HiddenDiscoveredKeys.Count >= ConfigValidator.MaxHiddenKeys)
            {
                return false;
            }

            config.HiddenDiscoveredKeys.Add(authHiddenKey);
        }

        conn.IsHidden = true;
        return true;
    }

    public static bool RestoreHiddenConnection(RdpDeckConfig config, string connectionId)
    {
        ArgumentNullException.ThrowIfNull(config);

        var conn = FindUniqueConnectionById(config, connectionId, out _);
        if (conn is null)
        {
            return false;
        }

        conn.IsHidden = false;
        var parsed = EndpointParser.TryParse(conn.OriginalEndpoint, conn.Port);
        var authKey = parsed.IsValid && parsed.Endpoint is not null
            ? parsed.Endpoint.NormalizedKey
            : null;
        if (!string.IsNullOrWhiteSpace(authKey))
        {
            config.HiddenDiscoveredKeys.RemoveAll(k => string.Equals(k, authKey, StringComparison.Ordinal));
        }

        return true;
    }

    public static bool DeleteFromRdpDeck(
        RdpDeckConfig config,
        string connectionId,
        bool forceDiscoveryExclusion = false,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var conn = FindUniqueConnectionById(config, connectionId, out _);
        return conn is not null && DeleteFromRdpDeck(config, conn, forceDiscoveryExclusion, utcNow);
    }

    public static bool DeleteFromRdpDeck(
        RdpDeckConfig config,
        ConnectionProfile targetProfile,
        bool forceDiscoveryExclusion = false,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(targetProfile);

        var index = FindExactProfileIndex(config, targetProfile);
        if (index < 0)
        {
            return false;
        }

        var conn = config.Connections[index];

        // FU-005: Always derive discovery exclusion key strictly from the authoritative parsed endpoint,
        // never trusting a supplied/stale DiscoveredKey that could point to an unrelated endpoint!
        string? exclusionKey = null;
        string? effectiveEndpoint = null;
        if (conn.Source == ConnectionSource.Discovered || forceDiscoveryExclusion)
        {
            var parsed = EndpointParser.TryParse(conn.OriginalEndpoint, conn.Port);
            if (parsed.IsValid && parsed.Endpoint is not null)
            {
                exclusionKey = parsed.Endpoint.NormalizedKey;
                effectiveEndpoint = parsed.Endpoint.EffectiveEndpoint;

                var alreadyExcluded = config.DeletedDiscoveredExclusions.Any(e =>
                    string.Equals(e.NormalizedKey, exclusionKey, StringComparison.Ordinal));
                if (!alreadyExcluded && config.DeletedDiscoveredExclusions.Count >= ConfigValidator.MaxDeletedExclusions)
                {
                    return false;
                }
            }
        }

        // Remove ONLY the exact selected connection profile instance; never remove other manual profiles
        // that happen to reference the same endpoint.
        config.Connections.RemoveAt(index);

        if (!string.IsNullOrWhiteSpace(exclusionKey) && !string.IsNullOrWhiteSpace(effectiveEndpoint))
        {
            AddOrUpdateDeletedExclusion(config, exclusionKey, effectiveEndpoint, conn.DisplayTitle, utcNow);
        }

        return true;
    }

    public static void AddOrUpdateDeletedExclusion(
        RdpDeckConfig config,
        string normalizedKey,
        string originalEndpoint,
        string? friendlyName,
        DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(normalizedKey) || string.IsNullOrWhiteSpace(originalEndpoint))
        {
            return;
        }

        // FU-005: Derive authoritative normalized key from parsed endpoint; refuse conflicting key metadata
        var parsed = EndpointParser.TryParse(originalEndpoint);
        if (!parsed.IsValid || parsed.Endpoint is null)
        {
            return;
        }

        if (!string.Equals(normalizedKey.Trim(), parsed.Endpoint.NormalizedKey, StringComparison.Ordinal))
        {
            return;
        }

        var authKey = parsed.Endpoint.NormalizedKey;
        var authEndpoint = parsed.Endpoint.EffectiveEndpoint;

        config.HiddenDiscoveredKeys.RemoveAll(k => string.Equals(k, authKey, StringComparison.Ordinal));

        var existing = config.DeletedDiscoveredExclusions.FirstOrDefault(e =>
            string.Equals(e.NormalizedKey, authKey, StringComparison.Ordinal));

        if (existing is null)
        {
            if (config.DeletedDiscoveredExclusions.Count >= ConfigValidator.MaxDeletedExclusions)
            {
                return;
            }

            config.DeletedDiscoveredExclusions.Add(new DeletedDiscoveredExclusion
            {
                NormalizedKey = authKey,
                OriginalEndpoint = authEndpoint,
                FriendlyName = friendlyName,
                DeletedAtUtc = utcNow ?? DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.OriginalEndpoint = authEndpoint;
            existing.FriendlyName = friendlyName;
            existing.DeletedAtUtc = utcNow ?? DateTimeOffset.UtcNow;
        }
    }

    public static bool RestoreDeletedExclusion(
        RdpDeckConfig config,
        string normalizedKey,
        out ConnectionProfile? restoredProfile)
    {
        restoredProfile = null;
        ArgumentNullException.ThrowIfNull(config);

        var exclusion = config.DeletedDiscoveredExclusions.FirstOrDefault(e =>
            string.Equals(e.NormalizedKey, normalizedKey, StringComparison.Ordinal));
        if (exclusion is null)
        {
            return false;
        }

        // If an existing discovered profile already matches, simply ensure it is visible
        var existing = config.Connections.FirstOrDefault(c =>
        {
            if (c.Source != ConnectionSource.Discovered) return false;
            var parsedConn = EndpointParser.TryParse(c.OriginalEndpoint, c.Port);
            return parsedConn.IsValid && parsedConn.Endpoint is not null
                && string.Equals(parsedConn.Endpoint.NormalizedKey, normalizedKey, StringComparison.Ordinal);
        });

        if (existing is not null)
        {
            config.DeletedDiscoveredExclusions.Remove(exclusion);
            existing.IsHidden = false;
            existing.DiscoveredKey = normalizedKey;
            restoredProfile = existing;
            return true;
        }

        // Recreate the local connection independently of Windows RDC history (respecting MaxConnections)
        var parsed = EndpointParser.TryParse(exclusion.OriginalEndpoint);
        if (parsed.IsValid && parsed.Endpoint is not null)
        {
            if (config.Connections.Count >= ConfigValidator.MaxConnections)
            {
                return false;
            }

            config.DeletedDiscoveredExclusions.Remove(exclusion);

            var nextSortOrder = config.Connections.Count == 0
                ? 0
                : config.Connections.Max(c => c.SortOrder) + 1;

            restoredProfile = new ConnectionProfile
            {
                Id = GenerateUniqueConnectionId(config),
                FriendlyName = string.IsNullOrWhiteSpace(exclusion.FriendlyName)
                    ? parsed.Endpoint.Host
                    : exclusion.FriendlyName,
                OriginalEndpoint = parsed.Endpoint.OriginalEndpoint,
                Host = parsed.Endpoint.Host,
                Port = parsed.Endpoint.Port,
                Source = ConnectionSource.Discovered,
                DiscoveredKey = parsed.Endpoint.NormalizedKey,
                IconKey = BuiltInIcons.DefaultIconKey,
                SortOrder = nextSortOrder
            };

            config.Connections.Add(restoredProfile);
            return true;
        }

        config.DeletedDiscoveredExclusions.Remove(exclusion);
        return true;
    }

    public static int RestoreAllDeletedExclusions(RdpDeckConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var keys = config.DeletedDiscoveredExclusions.Select(e => e.NormalizedKey).ToList();
        var count = 0;
        foreach (var key in keys)
        {
            if (RestoreDeletedExclusion(config, key, out _))
            {
                count++;
            }
        }

        return count;
    }

    public static bool DeleteManualOrHideDiscovered(RdpDeckConfig config, string connectionId)
    {
        ArgumentNullException.ThrowIfNull(config);

        var conn = config.Connections.FirstOrDefault(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (conn is null)
        {
            return false;
        }

        if (conn.Source == ConnectionSource.Discovered)
        {
            return HideConnection(config, connectionId);
        }

        return config.Connections.Remove(conn);
    }

    public static bool MoveConnectionOrder(RdpDeckConfig config, string connectionId, int delta, string? scopeGroupId = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var siblings = config.Connections
            .Where(c => !c.IsHidden && (scopeGroupId is null || string.Equals(c.GroupId, scopeGroupId, StringComparison.Ordinal)))
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var index = siblings.FindIndex(c => string.Equals(c.Id, connectionId, StringComparison.Ordinal));
        if (index < 0)
        {
            return false;
        }

        var targetIndex = index + delta;
        if (targetIndex < 0 || targetIndex >= siblings.Count)
        {
            return false;
        }

        // Normalize SortOrder values across siblings, then swap
        for (var i = 0; i < siblings.Count; i++)
        {
            siblings[i].SortOrder = i;
        }

        (siblings[index].SortOrder, siblings[targetIndex].SortOrder) =
            (siblings[targetIndex].SortOrder, siblings[index].SortOrder);

        return true;
    }

    public static OperationResult CreateGroup(RdpDeckConfig config, string name, out ConnectionGroup? created)
    {
        created = null;
        ArgumentNullException.ThrowIfNull(config);

        if (config.Groups.Count >= ConfigValidator.MaxGroups)
        {
            return OperationResult.Fail($"Cannot create group: maximum limit of {ConfigValidator.MaxGroups} groups reached.");
        }

        var trimmed = name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return OperationResult.Fail("Group name cannot be empty.");
        }

        if (trimmed.Length > 80 || trimmed.Any(char.IsControl))
        {
            return OperationResult.Fail("Group name must be 80 characters or fewer and contain no control characters.");
        }

        if (config.Groups.Any(g => string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return OperationResult.Fail($"A group named '{trimmed}' already exists.");
        }

        var nextOrder = config.Groups.Count == 0 ? 0 : config.Groups.Max(g => g.SortOrder) + 1;
        created = new ConnectionGroup
        {
            Id = GenerateUniqueGroupId(config),
            Name = trimmed,
            SortOrder = nextOrder
        };

        config.Groups.Add(created);
        return OperationResult.Ok;
    }

    public static OperationResult RenameGroup(RdpDeckConfig config, string groupId, string newName)
    {
        ArgumentNullException.ThrowIfNull(config);

        var group = config.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (group is null)
        {
            return OperationResult.Fail("Group not found.");
        }

        var trimmed = newName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 80 || trimmed.Any(char.IsControl))
        {
            return OperationResult.Fail("Group name must be non-empty, 80 characters or fewer, and contain no control characters.");
        }

        if (config.Groups.Any(g => !string.Equals(g.Id, groupId, StringComparison.Ordinal)
                                   && string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return OperationResult.Fail($"A group named '{trimmed}' already exists.");
        }

        group.Name = trimmed;
        return OperationResult.Ok;
    }

    public static bool ReorderGroup(RdpDeckConfig config, string groupId, int delta)
    {
        ArgumentNullException.ThrowIfNull(config);

        var ordered = config.Groups
            .OrderBy(g => g.SortOrder)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var index = ordered.FindIndex(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        var targetIndex = index + delta;
        if (index < 0 || targetIndex < 0 || targetIndex >= ordered.Count)
        {
            return false;
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].SortOrder = i;
        }

        (ordered[index].SortOrder, ordered[targetIndex].SortOrder) =
            (ordered[targetIndex].SortOrder, ordered[index].SortOrder);

        return true;
    }

    public static bool DeleteGroup(RdpDeckConfig config, string groupId)
    {
        ArgumentNullException.ThrowIfNull(config);

        var group = config.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
        if (group is null)
        {
            return false;
        }

        // Unassign connections in this group rather than deleting them
        foreach (var conn in config.Connections.Where(c => string.Equals(c.GroupId, groupId, StringComparison.Ordinal)))
        {
            conn.GroupId = null;
        }

        return config.Groups.Remove(group);
    }

    public static OperationResult AddCustomIcon(RdpDeckConfig config, string name, byte[] imageBytes, out CustomIconAsset? asset)
    {
        asset = null;
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(imageBytes);

        if (config.CustomIcons.Count >= ConfigValidator.MaxCustomIcons)
        {
            return OperationResult.Fail($"Cannot add custom icon: maximum limit of {ConfigValidator.MaxCustomIcons} custom icons reached.");
        }

        var check = EndpointParser.ValidateCustomIconBytes(imageBytes);
        if (!check.IsValid)
        {
            return OperationResult.Fail(check.ErrorMessage!);
        }

        var safeName = string.IsNullOrWhiteSpace(name) ? "Custom Icon" : name.Trim();
        if (safeName.Length > 80)
        {
            safeName = safeName[..80];
        }

        asset = new CustomIconAsset
        {
            Id = GenerateUniqueIconId(config),
            Name = safeName,
            ContentType = check.ContentType!,
            DataBase64 = Convert.ToBase64String(imageBytes)
        };

        config.CustomIcons.Add(asset);
        return OperationResult.Ok;
    }

    public static void RecordLaunchAttempt(ConnectionProfile profile, DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        // Records local launch timestamp only — does not assert remote session connectivity.
        profile.LastLaunchedUtc = utcNow ?? DateTimeOffset.UtcNow;
    }

    private static OperationResult ValidateProfileFields(string? usernameHint, RdpConnectionOptions? options)
    {
        var userCheck = EndpointParser.ValidateUsernameHint(usernameHint);
        if (!userCheck.IsValid)
        {
            return OperationResult.Fail(userCheck.ErrorMessage!);
        }

        if (options is not null)
        {
            var resCheck = EndpointParser.ValidateResolution(options.DesktopWidth, options.DesktopHeight);
            if (!resCheck.IsValid)
            {
                return OperationResult.Fail(resCheck.ErrorMessage!);
            }

            var gwCheck = EndpointParser.ValidateGatewayHostname(options.GatewayHostname);
            if (!gwCheck.IsValid)
            {
                return OperationResult.Fail(gwCheck.ErrorMessage!);
            }

            var rdpCheck = EndpointParser.ValidateAssociatedRdpFilePath(options.AssociatedRdpFilePath);
            if (!rdpCheck.IsValid)
            {
                return OperationResult.Fail(rdpCheck.ErrorMessage!);
            }
        }

        return OperationResult.Ok;
    }

    public static ConnectionProfile? FindUniqueConnectionById(
        RdpDeckConfig config,
        string connectionId,
        out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            errorMessage = "Connection ID is empty.";
            return null;
        }

        ConnectionProfile? found = null;
        foreach (var conn in config.Connections)
        {
            if (string.Equals(conn.Id, connectionId, StringComparison.Ordinal))
            {
                if (found is not null)
                {
                    errorMessage = $"Ambiguous duplicate connection ID '{connectionId}'. Operation refused.";
                    return null;
                }

                found = conn;
            }
        }

        if (found is null)
        {
            errorMessage = "Connection not found.";
        }

        return found;
    }

    public static string GenerateUniqueConnectionId(RdpDeckConfig config)
    {
        var existing = new HashSet<string>(config.Connections.Select(c => c.Id), StringComparer.Ordinal);
        string candidate;
        do
        {
            candidate = Guid.NewGuid().ToString("N");
        }
        while (!existing.Add(candidate));

        return candidate;
    }

    private static string GenerateUniqueGroupId(RdpDeckConfig config)
    {
        var existing = new HashSet<string>(config.Groups.Select(g => g.Id), StringComparer.Ordinal);
        string candidate;
        do
        {
            candidate = Guid.NewGuid().ToString("N");
        }
        while (!existing.Add(candidate));

        return candidate;
    }

    private static string GenerateUniqueIconId(RdpDeckConfig config)
    {
        var existing = new HashSet<string>(config.CustomIcons.Select(i => i.Id), StringComparer.Ordinal);
        string candidate;
        do
        {
            candidate = Guid.NewGuid().ToString("N");
        }
        while (!existing.Add(candidate));

        return candidate;
    }

    private static int FindExactProfileIndex(RdpDeckConfig config, ConnectionProfile targetProfile)
    {
        for (var i = 0; i < config.Connections.Count; i++)
        {
            if (ReferenceEquals(config.Connections[i], targetProfile))
            {
                return i;
            }
        }

        return -1;
    }

    private static string? ValidateGroupId(RdpDeckConfig config, string? groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return null;
        }

        return config.Groups.Any(g => string.Equals(g.Id, groupId, StringComparison.Ordinal))
            ? groupId
            : null;
    }
}
