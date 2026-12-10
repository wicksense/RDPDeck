using System.Globalization;
using System.Windows.Media;
using RDPDeck.Core.Models;
using RDPDeck.Services;

namespace RDPDeck.ViewModels;

public sealed class ConnectionTileViewModel : ObservableObject
{
    public ConnectionProfile Profile { get; }
    public string? GroupName { get; }
    public Geometry BuiltInIconGeometry { get; }
    public ImageSource? CustomIconImage { get; }

    public ConnectionTileViewModel(
        ConnectionProfile profile,
        string? groupName,
        IEnumerable<CustomIconAsset> customIcons)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        GroupName = groupName;
        BuiltInIconGeometry = IconHelper.GetBuiltInGeometry(profile.IconKey);
        CustomIconImage = IconHelper.TryLoadCustomIcon(profile.IconKey, customIcons);
    }

    public string Id => Profile.Id;
    public string FriendlyName => Profile.DisplayTitle;
    public string EndpointDisplay => Profile.Host;
    public string OriginalEndpoint => Profile.EffectiveEndpoint;
    public string EffectiveEndpoint => Profile.EffectiveEndpoint;
    public bool HasNonDefaultPort => Profile.HasNonDefaultPort;
    public string PortBadgeText => HasNonDefaultPort ? $":{Profile.Port}" : string.Empty;
    public string? UsernameHint => Profile.UsernameHint;
    public bool HasUsername => !string.IsNullOrWhiteSpace(Profile.UsernameHint);
    public string? Description => Profile.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Profile.Description);
    public bool IsFavorite => Profile.IsFavorite;
    public bool IsDiscovered => Profile.Source == ConnectionSource.Discovered;
    public bool HasCustomIcon => CustomIconImage is not null;
    public string? GroupId => Profile.GroupId;
    public bool HasGroup => !string.IsNullOrWhiteSpace(GroupName);

    public string FavoriteMenuLabel => IsFavorite ? "Remove from Favorites" : "Add to Favorites";
    public string RemoveMenuLabel => IsDiscovered ? "Hide from RDPDeck" : "Delete Connection";

    public string SourceBadgeText => Profile.Source switch
    {
        ConnectionSource.Discovered => "RDC History",
        ConnectionSource.ImportedRdp => "Imported .rdp",
        _ => "Manual"
    };

    public string OptionsBadgeText
    {
        get
        {
            var opts = Profile.RdpOptions;
            var parts = new List<string>();
            if (opts.FullScreen == true) parts.Add("Full Screen");
            else if (opts.FullScreen == false) parts.Add("Windowed");
            if (opts.UseAllMonitors == true) parts.Add("Multi-Monitor");
            else if (opts.UseAllMonitors == false) parts.Add("Single Monitor");
            if (opts.HasCustomResolution && opts.FullScreen != true) parts.Add($"{opts.DesktopWidth}×{opts.DesktopHeight}");
            if (opts.AdminSession == true) parts.Add("Admin");
            if (opts.PromptForCredentialsOnClient && !opts.HasAssociatedRdpFile) parts.Add("Client Prompt");
            if (opts.HasGateway) parts.Add("Gateway");
            if (opts.HasAssociatedRdpFile) parts.Add("Direct .rdp File");
            return string.Join(" · ", parts);
        }
    }

    public bool HasOptionsBadge => !string.IsNullOrEmpty(OptionsBadgeText);

    public string LastLaunchedText
    {
        get
        {
            if (!Profile.LastLaunchedUtc.HasValue)
            {
                return string.Empty;
            }

            var elapsed = DateTimeOffset.UtcNow - Profile.LastLaunchedUtc.Value;
            if (elapsed.TotalMinutes < 1) return "Launched just now";
            if (elapsed.TotalMinutes < 60) return $"Launched {(int)elapsed.TotalMinutes}m ago";
            if (elapsed.TotalHours < 24) return $"Launched {(int)elapsed.TotalHours}h ago";
            if (elapsed.TotalDays < 7) return $"Launched {(int)elapsed.TotalDays}d ago";
            return $"Launched {Profile.LastLaunchedUtc.Value.ToLocalTime().ToString("MMM d", CultureInfo.CurrentCulture)}";
        }
    }

    public bool HasLastLaunched => !string.IsNullOrEmpty(LastLaunchedText);

    public string AccessibleName
    {
        get
        {
            var portInfo = HasNonDefaultPort ? $", port {Profile.Port}" : string.Empty;
            var userInfo = HasUsername ? $", user {UsernameHint}" : string.Empty;
            var favInfo = IsFavorite ? ", favorite" : string.Empty;
            return $"{FriendlyName}, {EndpointDisplay}{portInfo}{userInfo}{favInfo}. Activate to launch Remote Desktop Connection.";
        }
    }
}
