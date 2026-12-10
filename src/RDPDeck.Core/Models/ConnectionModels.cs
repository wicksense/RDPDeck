using System.Text.Json.Serialization;

namespace RDPDeck.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionSource
{
    Discovered,
    Manual,
    ImportedRdp
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThemePreference
{
    System,
    Light,
    Dark
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ViewMode
{
    Grid,
    List
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TileSizePreference
{
    Small,
    Medium,
    Large
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionSortBy
{
    CustomOrder,
    Name,
    RecentlyLaunched
}

public sealed class RdpConnectionOptions
{
    public bool? FullScreen { get; set; }
    public bool? UseAllMonitors { get; set; }
    public int? DesktopWidth { get; set; }
    public int? DesktopHeight { get; set; }
    public bool? AdminSession { get; set; }
    public bool PromptForCredentialsOnClient { get; set; }
    public string? GatewayHostname { get; set; }
    public int? GatewayUsageMethod { get; set; }
    public string? AssociatedRdpFilePath { get; set; }
    public string? AssociatedRdpFileSha256 { get; set; }
    public List<string> UnsupportedImportedSettings { get; set; } = [];

    [JsonIgnore]
    public bool HasCustomResolution => DesktopWidth.HasValue && DesktopHeight.HasValue;

    [JsonIgnore]
    public bool HasGateway => !string.IsNullOrWhiteSpace(GatewayHostname);

    [JsonIgnore]
    public bool HasAssociatedRdpFile => !string.IsNullOrWhiteSpace(AssociatedRdpFilePath);

    [JsonIgnore]
    public bool HasAnyOverride =>
        FullScreen.HasValue
        || UseAllMonitors.HasValue
        || HasCustomResolution
        || AdminSession == true
        || PromptForCredentialsOnClient
        || HasGateway
        || HasAssociatedRdpFile;

    public RdpConnectionOptions Clone() => new()
    {
        FullScreen = FullScreen,
        UseAllMonitors = UseAllMonitors,
        DesktopWidth = DesktopWidth,
        DesktopHeight = DesktopHeight,
        AdminSession = AdminSession,
        PromptForCredentialsOnClient = PromptForCredentialsOnClient,
        GatewayHostname = GatewayHostname,
        GatewayUsageMethod = GatewayUsageMethod,
        AssociatedRdpFilePath = AssociatedRdpFilePath,
        AssociatedRdpFileSha256 = AssociatedRdpFileSha256,
        UnsupportedImportedSettings = [.. UnsupportedImportedSettings]
    };
}

public sealed class ConnectionProfile
{
    public const int DefaultRdpPort = 3389;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FriendlyName { get; set; } = string.Empty;
    public string OriginalEndpoint { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int? Port { get; set; }
    public string? UsernameHint { get; set; }
    public string? DiscoveredUsernameHint { get; set; }
    public string? Description { get; set; }
    public string? GroupId { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsHidden { get; set; }
    public int SortOrder { get; set; }
    public string IconKey { get; set; } = "computer";
    public ConnectionSource Source { get; set; } = ConnectionSource.Manual;
    public string? DiscoveredKey { get; set; }
    public DateTimeOffset? LastLaunchedUtc { get; set; }
    public RdpConnectionOptions RdpOptions { get; set; } = new();

    [JsonIgnore]
    public int EffectivePort => Port ?? DefaultRdpPort;

    [JsonIgnore]
    public bool HasNonDefaultPort => Port.HasValue && Port.Value != DefaultRdpPort;

    [JsonIgnore]
    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(FriendlyName) ? EffectiveEndpoint : FriendlyName;

    /// <summary>
    /// Single authoritative effective endpoint string combining host and effective port.
    /// Guarantees tiles, confirmation dialogs, copy actions, history matching, and mstsc.exe agree.
    /// </summary>
    [JsonIgnore]
    public string EffectiveEndpoint
    {
        get
        {
            var parsed = Validation.EndpointParser.TryParse(OriginalEndpoint, Port);
            if (parsed.IsValid && parsed.Endpoint is not null)
            {
                return parsed.Endpoint.EffectiveEndpoint;
            }

            if (!string.IsNullOrWhiteSpace(Host))
            {
                var isIpv6 = Host.Contains(':');
                if (HasNonDefaultPort)
                {
                    return isIpv6 ? $"[{Host}]:{Port!.Value}" : $"{Host}:{Port!.Value}";
                }
                return isIpv6 ? $"[{Host}]" : Host;
            }

            return OriginalEndpoint;
        }
    }

    [JsonIgnore]
    public bool HasExplicitUsernameOverride =>
        !string.IsNullOrWhiteSpace(UsernameHint)
        && (Source != ConnectionSource.Discovered
            || !string.Equals(UsernameHint, DiscoveredUsernameHint, StringComparison.Ordinal));

    public ConnectionProfile Clone() => new()
    {
        Id = Id,
        FriendlyName = FriendlyName,
        OriginalEndpoint = OriginalEndpoint,
        Host = Host,
        Port = Port,
        UsernameHint = UsernameHint,
        DiscoveredUsernameHint = DiscoveredUsernameHint,
        Description = Description,
        GroupId = GroupId,
        IsFavorite = IsFavorite,
        IsHidden = IsHidden,
        SortOrder = SortOrder,
        IconKey = IconKey,
        Source = Source,
        DiscoveredKey = DiscoveredKey,
        LastLaunchedUtc = LastLaunchedUtc,
        RdpOptions = RdpOptions.Clone()
    };
}

public sealed class ConnectionGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsCollapsed { get; set; }

    public ConnectionGroup Clone() => new()
    {
        Id = Id,
        Name = Name,
        SortOrder = SortOrder,
        IsCollapsed = IsCollapsed
    };
}

public sealed class CustomIconAsset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string ContentType { get; set; } = "image/png";
    public string DataBase64 { get; set; } = string.Empty;

    public CustomIconAsset Clone() => new()
    {
        Id = Id,
        Name = Name,
        ContentType = ContentType,
        DataBase64 = DataBase64
    };
}

public sealed class AppPreferences
{
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public ViewMode ViewMode { get; set; } = ViewMode.Grid;
    public TileSizePreference TileSize { get; set; } = TileSizePreference.Medium;
    public ConnectionSortBy SortBy { get; set; } = ConnectionSortBy.CustomOrder;
    public bool AutoDiscoverRdcHistory { get; set; } = true;
    public bool MinimizeAfterLaunch { get; set; }
    public bool RememberWindowBounds { get; set; } = true;
    public bool MinimizeToTray { get; set; }
    public bool LaunchAtSignIn { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    public static AppPreferences CreateDefaults() => new();

    public AppPreferences Clone() => new()
    {
        Theme = Theme,
        ViewMode = ViewMode,
        TileSize = TileSize,
        SortBy = SortBy,
        AutoDiscoverRdcHistory = AutoDiscoverRdcHistory,
        MinimizeAfterLaunch = MinimizeAfterLaunch,
        RememberWindowBounds = RememberWindowBounds,
        MinimizeToTray = MinimizeToTray,
        LaunchAtSignIn = LaunchAtSignIn,
        WindowLeft = WindowLeft,
        WindowTop = WindowTop,
        WindowWidth = WindowWidth,
        WindowHeight = WindowHeight,
        WindowMaximized = WindowMaximized
    };
}

public sealed class DeletedDiscoveredExclusion
{
    public string NormalizedKey { get; set; } = string.Empty;
    public string OriginalEndpoint { get; set; } = string.Empty;
    public string? FriendlyName { get; set; }
    public DateTimeOffset DeletedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DeletedDiscoveredExclusion Clone() => new()
    {
        NormalizedKey = NormalizedKey,
        OriginalEndpoint = OriginalEndpoint,
        FriendlyName = FriendlyName,
        DeletedAtUtc = DeletedAtUtc
    };
}

public sealed class RdpDeckConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DateTimeOffset? ExportedAtUtc { get; set; }
    public AppPreferences Preferences { get; set; } = AppPreferences.CreateDefaults();
    public List<ConnectionGroup> Groups { get; set; } = [];
    public List<ConnectionProfile> Connections { get; set; } = [];
    public List<CustomIconAsset> CustomIcons { get; set; } = [];
    public List<string> HiddenDiscoveredKeys { get; set; } = [];
    public List<DeletedDiscoveredExclusion> DeletedDiscoveredExclusions { get; set; } = [];

    public RdpDeckConfig Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        ExportedAtUtc = ExportedAtUtc,
        Preferences = Preferences.Clone(),
        Groups = Groups.Select(g => g.Clone()).ToList(),
        Connections = Connections.Select(c => c.Clone()).ToList(),
        CustomIcons = CustomIcons.Select(i => i.Clone()).ToList(),
        HiddenDiscoveredKeys = [.. HiddenDiscoveredKeys],
        DeletedDiscoveredExclusions = DeletedDiscoveredExclusions.Select(e => e.Clone()).ToList()
    };
}
