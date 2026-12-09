namespace RDPDeck.Core.Icons;

public sealed record BuiltInIconDescriptor(string Key, string DisplayName);

public static class BuiltInIcons
{
    public const string DefaultIconKey = "computer";
    public const string CustomPrefix = "custom:";

    public static IReadOnlyList<BuiltInIconDescriptor> All { get; } =
    [
        new("computer", "Desktop Computer"),
        new("server", "Server"),
        new("vm", "Virtual Machine"),
        new("laptop", "Laptop"),
        new("workstation", "Workstation"),
        new("cloud", "Cloud Host"),
        new("terminal", "Terminal / Admin"),
        new("database", "Database Server"),
        new("network", "Network Appliance"),
        new("shield", "Secure Jump Host")
    ];

    private static readonly HashSet<string> Keys = new(All.Select(i => i.Key), StringComparer.Ordinal);

    public static bool IsBuiltIn(string? key) => !string.IsNullOrEmpty(key) && Keys.Contains(key);

    public static bool IsCustom(string? key) =>
        !string.IsNullOrEmpty(key) && key.StartsWith(CustomPrefix, StringComparison.Ordinal) && key.Length > CustomPrefix.Length;

    public static string MakeCustomKey(string assetId) => $"{CustomPrefix}{assetId}";

    public static string? ExtractCustomAssetId(string? key) =>
        IsCustom(key) ? key![CustomPrefix.Length..] : null;
}
