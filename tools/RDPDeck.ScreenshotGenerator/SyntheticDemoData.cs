using RDPDeck.Core.Discovery;
using RDPDeck.Core.History;
using RDPDeck.Core.Launching;
using RDPDeck.Core.Models;

namespace RDPDeck.ScreenshotGenerator;

/// <summary>
/// Provides strictly fictional, RFC 2606 / RFC 5737 synthetic connections and in-memory
/// adapters so the screenshot harness never accesses real Windows Registry history,
/// never reads real user configuration, and never launches mstsc.exe.
/// </summary>
internal static class SyntheticDemoData
{
    public static readonly DateTimeOffset ReferenceUtc = new(2026, 12, 8, 16, 30, 0, TimeSpan.Zero);

    public sealed class FakeRegistryReader : IRdcRegistryReader
    {
        public RawRdcHistorySnapshot ReadCurrentUserHistory() => RawRdcHistorySnapshot.Empty;
    }

    public sealed class FakeMruRegistryStore : IRdcMruRegistryStore
    {
        private readonly List<RdcMruRegistryValue> _entries;

        public FakeMruRegistryStore()
        {
            _entries =
            [
                new("MRU0", RdcMruValueKind.String, "dev-win11-01.corp.example", 0),
                new("MRU1", RdcMruValueKind.String, "192.0.2.42:3390", 1),
                new("MRU2", RdcMruValueKind.String, "DEV-WIN11-01.corp.example:3389", 2),
                new("MRU3", RdcMruValueKind.String, "dc01.infra.example", 3),
                new("MRU4", RdcMruValueKind.String, "198.51.100.24", 4),
                new("MRU5", RdcMruValueKind.String, "fin-rpt-02.corp.example", 5)
            ];
        }

        public string DefaultKeyDisplayPath => @"HKEY_CURRENT_USER\Software\Microsoft\Terminal Server Client\Default";
        public IReadOnlyList<RdcMruRegistryValue> ReadMruValues() => _entries;
        public RdcMruRegistryValue? ReadSingleMruValue(string valueName) =>
            _entries.FirstOrDefault(e => string.Equals(e.ValueName, valueName, StringComparison.OrdinalIgnoreCase));
        public RdcMruSlotProbeResult ProbeMruSlot(string valueName)
        {
            var found = ReadSingleMruValue(valueName);
            return found is not null
                ? new RdcMruSlotProbeResult(found.ValueName, RdcMruSlotState.SupportedValue, found, found.ValueKind.ToString())
                : new RdcMruSlotProbeResult(valueName, RdcMruSlotState.Absent);
        }
        public void DeleteMruValue(string valueName) { /* Never modifies real registry */ }
        public void WriteMruValue(string valueName, RdcMruValueKind valueKind, string value) { /* Never modifies real registry */ }
    }

    public sealed class NoOpLauncher : IRdpLauncher
    {
        public LaunchResult Launch(ConnectionProfile profile) =>
            new(true, $"Launched Remote Desktop Connection for {profile.DisplayTitle}.", null, 0);
    }

    public sealed class FakeProcessInspector(bool isMstscRunning) : IRdcProcessInspector
    {
        public bool IsMstscRunning() => isMstscRunning;
    }

    public static RdpDeckConfig BuildDemoConfig()
    {
        var grpWorkstations = new ConnectionGroup { Id = "grp-work", Name = "Workstations", SortOrder = 0 };
        var grpLabVms = new ConnectionGroup { Id = "grp-vms", Name = "Lab Virtual Machines", SortOrder = 1 };
        var grpInfra = new ConnectionGroup { Id = "grp-infra", Name = "Infrastructure", SortOrder = 2 };
        var grpCloud = new ConnectionGroup { Id = "grp-cloud", Name = "Cloud & Jump Hosts", SortOrder = 3 };

        var now = DateTimeOffset.UtcNow;

        return new RdpDeckConfig
        {
            SchemaVersion = RdpDeckConfig.CurrentSchemaVersion,
            Preferences = new AppPreferences
            {
                Theme = ThemePreference.Light,
                ViewMode = ViewMode.Grid,
                TileSize = TileSizePreference.Medium,
                SortBy = ConnectionSortBy.CustomOrder,
                AutoDiscoverRdcHistory = true,
                MinimizeAfterLaunch = false,
                RememberWindowBounds = true,
                MinimizeToTray = false,
                LaunchAtSignIn = false
            },
            Groups = [grpWorkstations, grpLabVms, grpInfra, grpCloud],
            Connections =
            [
                new ConnectionProfile
                {
                    Id = "conn-dev-01",
                    FriendlyName = "Engineering Dev Box",
                    OriginalEndpoint = "dev-win11-01.corp.example",
                    Host = "dev-win11-01.corp.example",
                    UsernameHint = @"CORP\a.chen",
                    DiscoveredUsernameHint = @"CORP\a.chen",
                    Description = "Primary Windows 11 workstation",
                    GroupId = grpWorkstations.Id,
                    IsFavorite = true,
                    IconKey = "workstation",
                    Source = ConnectionSource.Discovered,
                    DiscoveredKey = "dev-win11-01.corp.example:3389",
                    SortOrder = 0,
                    LastLaunchedUtc = now.AddMinutes(-12),
                    RdpOptions = new RdpConnectionOptions { FullScreen = true }
                },
                new ConnectionProfile
                {
                    Id = "conn-build-arm64",
                    FriendlyName = "Build Agent ARM64",
                    OriginalEndpoint = "192.0.2.42:3390",
                    Host = "192.0.2.42",
                    Port = 3390,
                    UsernameHint = @"CI\buildsvc",
                    Description = "Native Windows ARM64 packaging node",
                    GroupId = grpWorkstations.Id,
                    IsFavorite = true,
                    IconKey = "server",
                    Source = ConnectionSource.Manual,
                    SortOrder = 1,
                    LastLaunchedUtc = now.AddMinutes(-47),
                    RdpOptions = new RdpConnectionOptions
                    {
                        AdminSession = true,
                        DesktopWidth = 1920,
                        DesktopHeight = 1080
                    }
                },
                new ConnectionProfile
                {
                    Id = "conn-dc-01",
                    FriendlyName = "Core Directory Server",
                    OriginalEndpoint = "dc01.infra.example",
                    Host = "dc01.infra.example",
                    UsernameHint = @"CORP\sec-admin",
                    DiscoveredUsernameHint = @"CORP\sec-admin",
                    Description = "Identity and policy administration",
                    GroupId = grpInfra.Id,
                    IsFavorite = true,
                    IconKey = "shield",
                    Source = ConnectionSource.Discovered,
                    DiscoveredKey = "dc01.infra.example:3389",
                    SortOrder = 2,
                    RdpOptions = new RdpConnectionOptions
                    {
                        AdminSession = true,
                        UseAllMonitors = true
                    }
                },
                new ConnectionProfile
                {
                    Id = "conn-qa-vm",
                    FriendlyName = "QA Sandbox Win11",
                    OriginalEndpoint = "198.51.100.24",
                    Host = "198.51.100.24",
                    UsernameHint = @"LAB\qa-tester",
                    DiscoveredUsernameHint = @"LAB\qa-tester",
                    Description = "Clean release verification VM",
                    GroupId = grpLabVms.Id,
                    IsFavorite = false,
                    IconKey = "vm",
                    Source = ConnectionSource.Discovered,
                    DiscoveredKey = "198.51.100.24:3389",
                    SortOrder = 3,
                    LastLaunchedUtc = now.AddHours(-2)
                },
                new ConnectionProfile
                {
                    Id = "conn-fin-rpt",
                    FriendlyName = "Analytics Reporting VM",
                    OriginalEndpoint = "fin-rpt-02.corp.example",
                    Host = "fin-rpt-02.corp.example",
                    UsernameHint = @"CORP\a.chen",
                    Description = "Quarterly BI and reporting workspace",
                    GroupId = grpLabVms.Id,
                    IsFavorite = false,
                    IconKey = "computer",
                    Source = ConnectionSource.Discovered,
                    DiscoveredKey = "fin-rpt-02.corp.example:3389",
                    SortOrder = 4,
                    RdpOptions = new RdpConnectionOptions
                    {
                        DesktopWidth = 1600,
                        DesktopHeight = 900
                    }
                },
                new ConnectionProfile
                {
                    Id = "conn-ipv6-lab",
                    FriendlyName = "IPv6 Lab Runner",
                    OriginalEndpoint = "[2001:db8:10::42]:3395",
                    Host = "2001:db8:10::42",
                    Port = 3395,
                    UsernameHint = @"LAB\net-test",
                    Description = "Dual-stack connectivity validation host",
                    GroupId = grpLabVms.Id,
                    IsFavorite = false,
                    IconKey = "laptop",
                    Source = ConnectionSource.Manual,
                    SortOrder = 5
                },
                new ConnectionProfile
                {
                    Id = "conn-sql-01",
                    FriendlyName = "SQL Replica Node",
                    OriginalEndpoint = "sql-prod-01.infra.example:3391",
                    Host = "sql-prod-01.infra.example",
                    Port = 3391,
                    UsernameHint = @"CORP\dba",
                    Description = "Read-replica maintenance console",
                    GroupId = grpInfra.Id,
                    IsFavorite = false,
                    IconKey = "database",
                    Source = ConnectionSource.Manual,
                    SortOrder = 6
                },
                new ConnectionProfile
                {
                    Id = "conn-bastion",
                    FriendlyName = "DMZ Jump Bastion",
                    OriginalEndpoint = "203.0.113.15",
                    Host = "203.0.113.15",
                    UsernameHint = @"OPS\netadmin",
                    Description = "Remote access via corporate RD Gateway",
                    GroupId = grpCloud.Id,
                    IsFavorite = false,
                    IconKey = "network",
                    Source = ConnectionSource.Manual,
                    SortOrder = 7,
                    RdpOptions = new RdpConnectionOptions
                    {
                        GatewayHostname = "rdg.corp.example",
                        GatewayUsageMethod = 2,
                        AdminSession = true
                    }
                },
                new ConnectionProfile
                {
                    Id = "conn-cloud-stage",
                    FriendlyName = "Staging Web Host",
                    OriginalEndpoint = "stage-web-03.cloud.example",
                    Host = "stage-web-03.cloud.example",
                    UsernameHint = @"CLOUD\deploy",
                    Description = "Pre-production release validation server",
                    GroupId = grpCloud.Id,
                    IsFavorite = false,
                    IconKey = "cloud",
                    Source = ConnectionSource.Manual,
                    SortOrder = 8,
                    RdpOptions = new RdpConnectionOptions
                    {
                        FullScreen = true,
                        GatewayHostname = "rdg.cloud.example",
                        GatewayUsageMethod = 1
                    }
                },
                new ConnectionProfile
                {
                    Id = "conn-hidden-01",
                    FriendlyName = "Decommissioned Lab VM",
                    OriginalEndpoint = "legacy-lab-01.corp.example",
                    Host = "legacy-lab-01.corp.example",
                    IsHidden = true,
                    Source = ConnectionSource.Discovered,
                    DiscoveredKey = "legacy-lab-01.corp.example:3389",
                    SortOrder = 9
                }
            ],
            HiddenDiscoveredKeys = ["legacy-lab-01.corp.example:3389"],
            DeletedDiscoveredExclusions =
            [
                new DeletedDiscoveredExclusion
                {
                    NormalizedKey = "old-test-09.corp.example:3389",
                    OriginalEndpoint = "old-test-09.corp.example",
                    FriendlyName = "Old Test Host",
                    DeletedAtUtc = now.AddDays(-2)
                }
            ]
        };
    }
}
