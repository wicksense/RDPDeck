using RDPDeck.Core.Discovery;
using RDPDeck.Core.Models;
using RDPDeck.Core.Services;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class RdcDiscoveryServiceTests
{
    private readonly RdcDiscoveryService _service = new();

    [Fact]
    public void ParseAndDeduplicate_CombinesMruAndServers_PreservesOriginalAndSkipsMalicious()
    {
        var snapshot = new RawRdcHistorySnapshot(
            MruEntries:
            [
                new RawMruEntry(0, "DevHost.example.internal"),
                new RawMruEntry(1, "192.0.2.42:3390"),
                new RawMruEntry(2, "[2001:db8::10]"),
                new RawMruEntry(3, "evil.host & calc.exe")
            ],
            ServerEntries:
            [
                new RawServerEntry("devhost.example.internal:3389", @"CORP\jdoe"),
                new RawServerEntry("2001:0db8::0010", "ipv6user"),
                new RawServerEntry("192.0.2.42", "defaultportuser"),
                new RawServerEntry("standalone.lab.local", "labadmin")
            ]);

        var result = _service.ParseAndDeduplicate(snapshot);

        Assert.Equal(1, result.SkippedInvalidCount);
        Assert.Equal(5, result.Connections.Count);

        // MRU0 preserved with original casing and enriched with UsernameHint from Servers
        Assert.Equal("DevHost.example.internal", result.Connections[0].Endpoint.OriginalEndpoint);
        Assert.Equal(@"CORP\jdoe", result.Connections[0].UsernameHint);

        // Distinct port kept separate from default port 3389
        Assert.Equal("192.0.2.42:3390", result.Connections[1].Endpoint.OriginalEndpoint);
        Assert.Null(result.Connections[1].UsernameHint);

        // Equivalent IPv6 deduplicated without DNS and enriched with UsernameHint
        Assert.Equal("[2001:db8::10]", result.Connections[2].Endpoint.OriginalEndpoint);
        Assert.Equal("ipv6user", result.Connections[2].UsernameHint);

        // 192.0.2.42 (port 3389) distinct from 192.0.2.42:3390
        Assert.Contains(result.Connections, c => c.Endpoint.OriginalEndpoint == "192.0.2.42" && c.UsernameHint == "defaultportuser");
    }

    [Fact]
    public void MergeIntoConfig_HandlesEmptyHistoryGracefully()
    {
        var config = new RdpDeckConfig();
        var merge = _service.MergeIntoConfig(config, RawRdcHistorySnapshot.Empty);

        Assert.Equal(0, merge.AddedCount);
        Assert.Equal(0, merge.UpdatedCount);
        Assert.Empty(config.Connections);
    }

    [Fact]
    public void MergeIntoConfig_PreservesUserCustomizedMetadataAndHiddenStateOnRefresh()
    {
        var config = new RdpDeckConfig();
        ConnectionManager.CreateGroup(config, "Work", out var workGroup);

        var initialSnapshot = new RawRdcHistorySnapshot(
            MruEntries:
            [
                new RawMruEntry(0, "DevHost.example.internal"),
                new RawMruEntry(1, "oldbox.internal")
            ],
            ServerEntries:
            [
                new RawServerEntry("DevHost.example.internal", @"CORP\alice")
            ]);

        var firstMerge = _service.MergeIntoConfig(config, initialSnapshot);
        Assert.Equal(2, firstMerge.AddedCount);

        var workVm = config.Connections.Single(c => c.Host == "DevHost.example.internal");
        workVm.FriendlyName = "Primary Windows Dev VM";
        workVm.Description = "Main build box";
        workVm.GroupId = workGroup!.Id;
        workVm.IsFavorite = true;
        workVm.IconKey = "vm";
        workVm.UsernameHint = @"CORP\alice-admin";
        workVm.RdpOptions.FullScreen = true;
        var launchTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        workVm.LastLaunchedUtc = launchTime;

        var oldBox = config.Connections.Single(c => c.Host == "oldbox.internal");
        ConnectionManager.HideConnection(config, oldBox.Id);

        // Refresh with same entries + a new one
        var refreshSnapshot = new RawRdcHistorySnapshot(
            MruEntries:
            [
                new RawMruEntry(0, "devhost.example.internal"),
                new RawMruEntry(1, "oldbox.internal"),
                new RawMruEntry(2, "newserver.internal")
            ],
            ServerEntries:
            [
                new RawServerEntry("DevHost.example.internal", @"CORP\alice"),
                new RawServerEntry("newserver.internal", "svc")
            ]);

        var secondMerge = _service.MergeIntoConfig(config, refreshSnapshot);

        Assert.Equal(1, secondMerge.AddedCount);
        Assert.Equal(1, secondMerge.SkippedHiddenCount);
        Assert.Equal(3, config.Connections.Count);

        // Customized metadata preserved intact
        Assert.Equal("Primary Windows Dev VM", workVm.FriendlyName);
        Assert.Equal("Main build box", workVm.Description);
        Assert.Equal(workGroup.Id, workVm.GroupId);
        Assert.True(workVm.IsFavorite);
        Assert.Equal("vm", workVm.IconKey);
        Assert.Equal(@"CORP\alice-admin", workVm.UsernameHint);
        Assert.True(workVm.RdpOptions.FullScreen);
        Assert.Equal(launchTime, workVm.LastLaunchedUtc);

        // Hidden connection stays hidden and is NOT duplicated
        Assert.True(oldBox.IsHidden);
        Assert.Single(config.Connections, c => c.Host.Equals("oldbox.internal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MergeIntoConfig_AllowsMultipleManualProfilesForSameEndpoint()
    {
        var config = new RdpDeckConfig();

        ConnectionManager.AddManualConnection(
            config, "DevHost.example.internal", null, "Dev VM (Full Screen)", null, null, null, true, "vm",
            new RdpConnectionOptions { FullScreen = true }, out _);
        ConnectionManager.AddManualConnection(
            config, "DevHost.example.internal", null, "Dev VM (Admin Window)", "admin", null, null, false, "terminal",
            new RdpConnectionOptions { AdminSession = true, DesktopWidth = 1600, DesktopHeight = 900 }, out _);

        var snapshot = new RawRdcHistorySnapshot(
            MruEntries: [new RawMruEntry(0, "DevHost.example.internal")],
            ServerEntries: []);

        _service.MergeIntoConfig(config, snapshot);

        // Both manual profiles + discovered profile exist independently
        Assert.Equal(3, config.Connections.Count);
        Assert.Equal(2, config.Connections.Count(c => c.Source == ConnectionSource.Manual));
        Assert.Equal(1, config.Connections.Count(c => c.Source == ConnectionSource.Discovered));
    }
}
