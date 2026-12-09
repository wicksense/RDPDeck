using System.Runtime.InteropServices;

namespace RDPDeck.Windows.Integration;

/// <summary>
/// Lightweight Win32 Shell_NotifyIconW system tray integration with zero WinForms dependency.
/// Works natively on both Windows 11 x64 and ARM64.
/// </summary>
public sealed class WindowsTrayIcon : IDisposable
{
    public const int WmTrayCallback = 0x0400 + 0x420; // WM_USER + 0x420

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmNonotify = 0x0080;

    private const uint CmdOpen = 1001;
    private const uint CmdExit = 1002;

    private readonly IntPtr _hwnd;
    private readonly uint _iconId = 1;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _isVisible;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public WindowsTrayIcon(IntPtr windowHandle, string tooltip = "RDPDeck")
    {
        _hwnd = windowHandle;
        LoadAppIcon();
        Tooltip = tooltip;
    }

    public string Tooltip { get; private set; }

    public void Show()
    {
        if (_disposed || _hwnd == IntPtr.Zero || _isVisible)
        {
            return;
        }

        var data = CreateNotifyIconData();
        if (Shell_NotifyIconW(NimAdd, ref data))
        {
            _isVisible = true;
        }
    }

    public void Hide()
    {
        if (_disposed || !_isVisible || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateNotifyIconData();
        _ = Shell_NotifyIconW(NimDelete, ref data);
        _isVisible = false;
    }

    public void UpdateTooltip(string tooltip)
    {
        Tooltip = tooltip;
        if (_isVisible && !_disposed)
        {
            var data = CreateNotifyIconData();
            _ = Shell_NotifyIconW(NimModify, ref data);
        }
    }

    public IntPtr HandleWindowMessage(int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmTrayCallback || _disposed)
        {
            return IntPtr.Zero;
        }

        var mouseEvent = (int)(lParam.ToInt64() & 0xFFFF);
        switch (mouseEvent)
        {
            case WmLButtonUp:
            case WmLButtonDblClk:
                handled = true;
                OpenRequested?.Invoke();
                break;

            case WmRButtonUp:
            case WmContextMenu:
                handled = true;
                ShowContextMenu();
                break;
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(menu, MfString, (nuint)CmdOpen, "Open RDPDeck");
            AppendMenuW(menu, MfSeparator, (nuint)0, null);
            AppendMenuW(menu, MfString, (nuint)CmdExit, "Exit");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);

            var selected = TrackPopupMenuEx(
                menu,
                TpmRightButton | TpmReturnCmd | TpmNonotify,
                pt.X,
                pt.Y,
                _hwnd,
                IntPtr.Zero);

            if (selected == CmdOpen)
            {
                OpenRequested?.Invoke();
            }
            else if (selected == CmdExit)
            {
                ExitRequested?.Invoke();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void LoadAppIcon()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                var smallIcons = new IntPtr[1];
                var extracted = ExtractIconExW(exePath, 0, null, smallIcons, 1);
                if (extracted > 0 && smallIcons[0] != IntPtr.Zero)
                {
                    _hIcon = smallIcons[0];
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch
        {
            // Fallback below
        }

        // Standard IDI_APPLICATION = 32512
        _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512));
        _ownsIcon = false;
    }

    private NotifyIconDataW CreateNotifyIconData()
    {
        var tip = Tooltip.Length > 127 ? Tooltip[..127] : Tooltip;
        return new NotifyIconDataW
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
            hWnd = _hwnd,
            uID = _iconId,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon,
            szTip = tip
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Hide();
        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        _disposed = true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        IntPtr[]? phiconLarge,
        IntPtr[]? phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    // H-004: uIDNewItem is Win32 UINT_PTR (pointer-sized on both x64 and ARM64)
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(
        IntPtr hMenu,
        uint uFlags,
        int x,
        int y,
        IntPtr hwnd,
        IntPtr lptpm);
}
