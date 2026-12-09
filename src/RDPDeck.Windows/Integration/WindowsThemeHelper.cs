using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace RDPDeck.Windows.Integration;

public static class WindowsThemeHelper
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private const uint DwmwaUseImmersiveDarkMode = 20;
    private const uint DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    public static bool IsWindowsDarkModePreferred()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            if (key?.GetValue(AppsUseLightThemeValue) is int lightThemeValue)
            {
                return lightThemeValue == 0;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Fallback to Light if registry is inaccessible.
        }

        return false;
    }

    public static void ApplyWindowFrameStyling(IntPtr hwnd, bool useDarkTitleBar)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var darkModeValue = useDarkTitleBar ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkModeValue, (uint)sizeof(int));

            var cornerPreference = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, (uint)sizeof(int));
        }
        catch
        {
            // Safe no-op on OS builds that do not expose these DWM attributes.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        uint dwAttribute,
        ref int pvAttribute,
        uint cbAttribute);
}
