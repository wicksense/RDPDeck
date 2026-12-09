using RDPDeck.Core.Models;
using RDPDeck.Core.Query;
using RDPDeck.Core.Services;
using Xunit;

namespace RDPDeck.Core.Tests;

public sealed class ConnectionQueryAndManagerTests
{
    [Fact]
    public void SearchAndSort_MatchesNameEndpointDescriptionUsernameAndGroup()
    {
        var config = new RdpDeckConfig();
        ConnectionManager.CreateGroup(config, "Virtual Machines", out var vmGroup);
        ConnectionManager.CreateGroup(config, "Remote Servers", out var srvGroup);

        ConnectionManager.AddManualConnection(
            config, "192.0.2.42", 3390, "Zeta Build", "builder", "ARM64 compile box", vmGroup!.Id, true, "vm", null, out var c1);
        ConnectionManager.AddManualConnection(
            config, "alpha.internal", null, "Alpha Web", "webadmin", "Staging host", srvGroup!.Id, false, "server", null, out var c2);

        ConnectionManager.RecordLaunchAttempt(c2!, DateTimeOffset.UtcNow);
        ConnectionManager.RecordLaunchAttempt(c1!, DateTimeOffset.UtcNow.AddHours(-2));

        // Search by group name
        var byGroup = ConnectionQueryService.FilterAndSort(config.Connections, config.Groups, "Virtual Machines", ConnectionSortBy.Name);
        Assert.Single(byGroup);
        Assert.Equal(c1!.Id, byGroup[0].Id);

        // Search by description
        var byDesc = ConnectionQueryService.FilterAndSort(config.Connections, config.Groups, "Staging", ConnectionSortBy.Name);
        Assert.Single(byDesc);
        Assert.Equal(c2!.Id, byDesc[0].Id);

        // Search by non-default port
        var byPort = ConnectionQueryService.FilterAndSort(config.Connections, config.Groups, "3390", ConnectionSortBy.Name);
        Assert.Single(byPort);
        Assert.Equal(c1.Id, byPort[0].Id);

        // Sort by Name
        var sortedByName = ConnectionQueryService.FilterAndSort(config.Connections, config.Groups, null, ConnectionSortBy.Name);
        Assert.Equal(["Alpha Web", "Zeta Build"], sortedByName.Select(c => c.FriendlyName).ToArray());

        // Sort by RecentlyLaunched
        var sortedByRecent = ConnectionQueryService.FilterAndSort(config.Connections, config.Groups, null, ConnectionSortBy.RecentlyLaunched);
        Assert.Equal(["Alpha Web", "Zeta Build"], sortedByRecent.Select(c => c.FriendlyName).ToArray());
    }

    [Fact]
    public void Sections_IncludeFavoritesRecentGroupsAndUngrouped()
    {
        var config = new RdpDeckConfig();
        ConnectionManager.CreateGroup(config, "Work", out var work);
        ConnectionManager.AddManualConnection(config, "vm1.internal", null, "VM 1", null, null, work!.Id, true, "vm", null, out var c1);
        ConnectionManager.AddManualConnection(config, "nas.internal", null, "Home NAS", null, null, null, false, "server", null, out _);
        ConnectionManager.RecordLaunchAttempt(c1!, DateTimeOffset.UtcNow);

        var sections = ConnectionQueryService.BuildSections(config, null, ConnectionSortBy.CustomOrder);

        Assert.Contains(sections, s => s.IsFavoritesSection && s.Connections.Count == 1);
        Assert.Contains(sections, s => s.IsRecentSection && s.Connections.Count == 1);
        Assert.Contains(sections, s => s.GroupId == work.Id && s.Connections.Count == 1);
        Assert.Contains(sections, s => s.IsUngroupedSection && s.Connections.Count == 1);
    }

    [Fact]
    public void GroupLifecycleAndConnectionReordering_WorkCorrectly()
    {
        var config = new RdpDeckConfig();
        Assert.True(ConnectionManager.CreateGroup(config, "Home", out var home).Success);
        Assert.True(ConnectionManager.CreateGroup(config, "Work", out var work).Success);
        Assert.False(ConnectionManager.CreateGroup(config, "home", out _).Success); // duplicate case-insensitive

        Assert.True(ConnectionManager.RenameGroup(config, work!.Id, "Office").Success);
        Assert.True(ConnectionManager.ReorderGroup(config, work.Id, -1));
        Assert.True(work.SortOrder < home!.SortOrder);

        ConnectionManager.AddManualConnection(config, "a.internal", null, "A", null, null, work.Id, false, null, null, out var a);
        ConnectionManager.AddManualConnection(config, "b.internal", null, "B", null, null, work.Id, false, null, null, out var b);

        Assert.True(ConnectionManager.MoveConnectionOrder(config, b!.Id, -1, work.Id));
        Assert.True(b.SortOrder < a!.SortOrder);

        // Deleting group preserves connections as ungrouped
        Assert.True(ConnectionManager.DeleteGroup(config, work.Id));
        Assert.Null(a.GroupId);
        Assert.Null(b.GroupId);
        Assert.Equal(2, config.Connections.Count);

        // Duplicating creates an independent manual profile for the same endpoint
        var dup = ConnectionManager.DuplicateConnection(config, a.Id);
        Assert.NotNull(dup);
        Assert.NotEqual(a.Id, dup!.Id);
        Assert.Equal(a.OriginalEndpoint, dup.OriginalEndpoint);
        Assert.Equal(3, config.Connections.Count);
    }
}
