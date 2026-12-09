using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using RDPDeck.Core.Models;
using RDPDeck.Windows.Integration;

namespace RDPDeck.Services;

public sealed class ThemeManager : IDisposable
{
    private const string LightThemeUri = "pack://application:,,,/RDPDeck;component/Themes/LightTheme.xaml";
    private const string DarkThemeUri = "pack://application:,,,/RDPDeck;component/Themes/DarkTheme.xaml";

    private ThemePreference _currentPreference = ThemePreference.System;
    private ResourceDictionary? _activePaletteDictionary;
    private bool _disposed;

    public bool IsDarkThemeActive { get; private set; }

    public ThemeManager()
    {
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
    }

    public void ApplyTheme(ThemePreference preference)
    {
        _currentPreference = preference;
        var isDark = ResolveIsDark(preference);
        IsDarkThemeActive = isDark;

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

#pragma warning disable WPF0001
        app.ThemeMode = preference switch
        {
            ThemePreference.Light => ThemeMode.Light,
            ThemePreference.Dark => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001

        var targetUri = new Uri(isDark ? DarkThemeUri : LightThemeUri, UriKind.Absolute);
        var nextDictionary = new ResourceDictionary { Source = targetUri };

        var merged = app.Resources.MergedDictionaries;
        var existingIdx = -1;
        for (var i = 0; i < merged.Count; i++)
        {
            var src = merged[i].Source?.OriginalString;
            if (merged[i] == _activePaletteDictionary
                || (src is not null
                    && (src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
                        || src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase))))
            {
                existingIdx = i;
                break;
            }
        }

        if (existingIdx >= 0)
        {
            merged[existingIdx] = nextDictionary;
        }
        else
        {
            merged.Insert(0, nextDictionary);
        }

        // Remove any stray duplicate Light/Dark palette dictionaries so the active palette always wins
        for (var i = merged.Count - 1; i >= 0; i--)
        {
            if (i == existingIdx) continue;
            var src = merged[i].Source?.OriginalString;
            if (src is not null
                && (src.EndsWith("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)
                    || src.EndsWith("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                merged.RemoveAt(i);
            }
        }

        _activePaletteDictionary = nextDictionary;

        foreach (Window window in app.Windows)
        {
            ApplyWindowChrome(window);
        }
    }

    public void ApplyWindowChrome(Window window)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle != IntPtr.Zero)
        {
            WindowsThemeHelper.ApplyWindowFrameStyling(helper.Handle, IsDarkThemeActive);
        }
    }

    public static bool ResolveIsDark(ThemePreference preference) => preference switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        _ => WindowsThemeHelper.IsWindowsDarkModePreferred()
    };

    private void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentPreference != ThemePreference.System || _disposed)
        {
            return;
        }

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        app.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed && _currentPreference == ThemePreference.System)
            {
                ApplyTheme(ThemePreference.System);
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        _disposed = true;
    }
}
