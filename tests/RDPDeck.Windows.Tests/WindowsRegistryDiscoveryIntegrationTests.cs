using Microsoft.Win32;
using RDPDeck.Core.Discovery;
using RDPDeck.Windows.Registry;
using Xunit;

namespace RDPDeck.Windows.Tests;

public sealed class WindowsRegistryDiscoveryIntegrationTests : IDisposable
{
    private readonly string _isolatedBasePath = $@"Software\RDPDeck_AutomatedTests\{Guid.NewGuid():N}";

    [Fact]
    public void ReadCurrentUserHistory_ReadsIsolatedSyntheticMruAndServersWithoutModifyingKeys()
    {
        using (var defaultKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Default"))
        {
            defaultKey.SetValue("MRU0", "DevHost.example.internal", RegistryValueKind.String);
            defaultKey.SetValue("MRU1", "192.0.2.42:3390", RegistryValueKind.String);
            defaultKey.SetValue("MRU2", "[2001:db8::10]", RegistryValueKind.String);
            defaultKey.SetValue("NonMruValue", "ignored", RegistryValueKind.String);
            defaultKey.SetValue("MRU3", new byte[] { 1, 2, 3 }, RegistryValueKind.Binary);
        }

        using (var server1 = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Servers\DevHost.example.internal"))
        {
            server1.SetValue("UsernameHint", @"CORP\alice", RegistryValueKind.String);
            server1.SetValue("CertHash", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, RegistryValueKind.Binary);
        }

        using (var server2 = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{_isolatedBasePath}\Servers\saved-only.lab.local"))
        {
            server2.SetValue("UsernameHint", "labadmin", RegistryValueKind.String);
        }

        var reader = new WindowsRdcRegistryReader(_isolatedBasePath);
        var snapshot = reader.ReadCurrentUserHistory();

        Assert.Equal(3, snapshot.MruEntries.Count);
        Assert.Equal(2, snapshot.ServerEntries.Count);

        var parsed = new RdcDiscoveryService().ParseAndDeduplicate(snapshot);
        Assert.Equal(4, parsed.Connections.Count);
        Assert.Equal("DevHost.example.internal", parsed.Connections[0].Endpoint.OriginalEndpoint);
        Assert.Equal(@"CORP\alice", parsed.Connections[0].UsernameHint);
        Assert.Contains(parsed.Connections, c => c.Endpoint.OriginalEndpoint == "saved-only.lab.local" && c.UsernameHint == "labadmin");

        // Verify original registry entries were not modified or deleted
        using var verifyKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{_isolatedBasePath}\Default", writable: false);
        Assert.NotNull(verifyKey);
        Assert.Equal("DevHost.example.internal", verifyKey!.GetValue("MRU0"));
    }

    [Fact]
    public void ReadCurrentUserHistory_MissingKeys_ReturnsEmptyGracefully()
    {
        var missingPath = $@"Software\RDPDeck_AutomatedTests\DoesNotExist_{Guid.NewGuid():N}";
        var reader = new WindowsRdcRegistryReader(missingPath);
        var snapshot = reader.ReadCurrentUserHistory();

        Assert.Empty(snapshot.MruEntries);
        Assert.Empty(snapshot.ServerEntries);
    }

    public void Dispose()
    {
        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_isolatedBasePath, throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore cleanup failures
        }
    }
}
