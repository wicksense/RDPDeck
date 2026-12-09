using System.IO;
using RDPDeck.Windows.Integration;
using Xunit;

namespace RDPDeck.Windows.Tests;

public sealed class WindowsStartupManagerTests : IDisposable
{
    private readonly string _isolatedRunKey = $@"Software\RDPDeck_AutomatedTests\{Guid.NewGuid():N}\Run";

    [Fact]
    public void StartupRegistration_DisabledByDefault_CanEnableAndDisableCleanly()
    {
        var manager = new WindowsStartupManager(_isolatedRunKey, "RDPDeckTest");

        Assert.False(manager.IsEnabled());

        var enableRes = manager.SetEnabled(true, @"C:\Program Files\RDPDeck\RDPDeck.exe");
        Assert.True(enableRes.Success, enableRes.ErrorMessage);
        Assert.True(manager.IsEnabled());

        var disableRes = manager.SetEnabled(false);
        Assert.True(disableRes.Success, disableRes.ErrorMessage);
        Assert.False(manager.IsEnabled());
    }

    [Fact]
    public void StartupRegistration_RejectsNonExecutableOrRelativePaths()
    {
        var manager = new WindowsStartupManager(_isolatedRunKey, "RDPDeckTest");

        Assert.False(manager.SetEnabled(true, "relative.exe").Success);
        Assert.False(manager.SetEnabled(true, @"C:\temp\script.bat").Success);
        Assert.False(manager.IsEnabled());
    }

    public void Dispose()
    {
        try
        {
            var parent = Path.GetDirectoryName(_isolatedRunKey);
            if (!string.IsNullOrEmpty(parent))
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent, throwOnMissingSubKey: false);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
