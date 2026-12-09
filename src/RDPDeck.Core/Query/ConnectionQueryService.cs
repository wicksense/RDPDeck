using RDPDeck.Core.Models;

namespace RDPDeck.Core.Query;

public sealed record ConnectionSection(
    string SectionId,
    string Title,
    string? GroupId,
    bool IsFavoritesSection,
    bool IsRecentSection,
    bool IsUngroupedSection,
    bool IsCollapsed,
    IReadOnlyList<ConnectionProfile> Connections);

public static class ConnectionQueryService
{
    public const int DefaultMaxRecentItems = 6;

    public static IReadOnlyList<ConnectionProfile> FilterAndSort(
        IEnumerable<ConnectionProfile> connections,
        IEnumerable<ConnectionGroup> groups,
        string? searchQuery,
        ConnectionSortBy sortBy,
        bool includeHidden = false)
    {
        var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group is not null && !string.IsNullOrWhiteSpace(group.Id))
            {
                groupNames.TryAdd(group.Id, group.Name ?? string.Empty);
            }
        }
        var trimmedQuery = searchQuery?.Trim();

        var filtered = connections.Where(c => includeHidden || !c.IsHidden);

        if (!string.IsNullOrEmpty(trimmedQuery))
        {
            filtered = filtered.Where(c => MatchesSearch(c, groupNames, trimmedQuery));
        }

        return ApplySort(filtered, sortBy).ToList();
    }

    public static IReadOnlyList<ConnectionProfile> GetFavorites(
        IEnumerable<ConnectionProfile> visibleConnections,
        ConnectionSortBy sortBy)
    {
        return ApplySort(visibleConnections.Where(c => c.IsFavorite && !c.IsHidden), sortBy).ToList();
    }

    public static IReadOnlyList<ConnectionProfile> GetRecentlyLaunched(
        IEnumerable<ConnectionProfile> visibleConnections,
        int maxCount = DefaultMaxRecentItems)
    {
        return visibleConnections
            .Where(c => !c.IsHidden && c.LastLaunchedUtc.HasValue)
            .OrderByDescending(c => c.LastLaunchedUtc!.Value)
            .ThenBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    public static IReadOnlyList<ConnectionSection> BuildSections(
        RdpDeckConfig config,
        string? searchQuery,
        ConnectionSortBy sortBy,
        int maxRecentItems = DefaultMaxRecentItems)
    {
        ArgumentNullException.ThrowIfNull(config);

        var filtered = FilterAndSort(config.Connections, config.Groups, searchQuery, sortBy, includeHidden: false);
        var sections = new List<ConnectionSection>();
        var isSearching = !string.IsNullOrWhiteSpace(searchQuery);

        // 1. Favorites
        var favorites = GetFavorites(filtered, sortBy);
        if (favorites.Count > 0)
        {
            sections.Add(new ConnectionSection(
                SectionId: "favorites",
                Title: "Favorites",
                GroupId: null,
                IsFavoritesSection: true,
                IsRecentSection: false,
                IsUngroupedSection: false,
                IsCollapsed: false,
                Connections: favorites));
        }

        // 2. Recently Launched (shown when not filtering or when matching items exist)
        if (!isSearching)
        {
            var recent = GetRecentlyLaunched(filtered, maxRecentItems);
            if (recent.Count > 0)
            {
                sections.Add(new ConnectionSection(
                    SectionId: "recent",
                    Title: "Recently Launched",
                    GroupId: null,
                    IsFavoritesSection: false,
                    IsRecentSection: true,
                    IsUngroupedSection: false,
                    IsCollapsed: false,
                    Connections: recent));
            }
        }

        // 3. User-defined Groups in custom group order (deduplicated defensively by ID)
        var validGroupIds = new HashSet<string>(StringComparer.Ordinal);
        var uniqueGroups = new List<ConnectionGroup>();
        foreach (var group in config.Groups.OrderBy(g => g.SortOrder).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (group is not null && !string.IsNullOrWhiteSpace(group.Id) && validGroupIds.Add(group.Id))
            {
                uniqueGroups.Add(group);
            }
        }

        foreach (var group in uniqueGroups)
        {
            var groupItems = filtered
                .Where(c => string.Equals(c.GroupId, group.Id, StringComparison.Ordinal))
                .ToList();

            if (groupItems.Count > 0 || !isSearching)
            {
                sections.Add(new ConnectionSection(
                    SectionId: $"group:{group.Id}",
                    Title: group.Name,
                    GroupId: group.Id,
                    IsFavoritesSection: false,
                    IsRecentSection: false,
                    IsUngroupedSection: false,
                    IsCollapsed: !isSearching && group.IsCollapsed,
                    Connections: groupItems));
            }
        }

        // 4. Ungrouped connections
        var ungrouped = filtered
            .Where(c => string.IsNullOrWhiteSpace(c.GroupId) || !validGroupIds.Contains(c.GroupId))
            .ToList();

        if (ungrouped.Count > 0)
        {
            var title = config.Groups.Count > 0 ? "Other Connections" : "Connections";
            sections.Add(new ConnectionSection(
                SectionId: "ungrouped",
                Title: title,
                GroupId: null,
                IsFavoritesSection: false,
                IsRecentSection: false,
                IsUngroupedSection: true,
                IsCollapsed: false,
                Connections: ungrouped));
        }

        return sections;
    }

    private static bool MatchesSearch(
        ConnectionProfile conn,
        Dictionary<string, string> groupNames,
        string query)
    {
        if (conn.FriendlyName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (conn.OriginalEndpoint.Contains(query, StringComparison.OrdinalIgnoreCase)
            || conn.Host.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (conn.Port.HasValue && conn.Port.Value.ToString().Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(conn.Description)
            && conn.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(conn.UsernameHint)
            && conn.UsernameHint.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(conn.GroupId)
            && groupNames.TryGetValue(conn.GroupId, out var groupName)
            && groupName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static IEnumerable<ConnectionProfile> ApplySort(
        IEnumerable<ConnectionProfile> items,
        ConnectionSortBy sortBy)
    {
        return sortBy switch
        {
            ConnectionSortBy.Name => items
                .OrderBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.OriginalEndpoint, StringComparer.OrdinalIgnoreCase),

            ConnectionSortBy.RecentlyLaunched => items
                .OrderByDescending(c => c.LastLaunchedUtc.HasValue)
                .ThenByDescending(c => c.LastLaunchedUtc)
                .ThenBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase),

            _ => items
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.DisplayTitle, StringComparer.OrdinalIgnoreCase)
        };
    }
}
