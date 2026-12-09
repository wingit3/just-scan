using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace JustScan.Services;

/// <summary>How the app chooses its colour theme.</summary>
public enum AppTheme
{
    /// <summary>Follow the Windows app theme until the user picks one.</summary>
    System,
    Light,
    Dark,
}

public static class ThemeManager
{
    private const string ThemeFolder = "Themes/";

    // DWMWA_USE_IMMERSIVE_DARK_MODE on Windows 10 2004+ and Windows 11.
    private const int DwmUseImmersiveDarkMode = 20;

    public static bool IsDark { get; private set; }

    public static bool ResolveDark(AppTheme theme) => theme switch
    {
        AppTheme.Dark => true,
        AppTheme.Light => false,
        _ => SystemPrefersDark(),
    };

    /// <summary>Reads the Windows "app mode" setting. Defaults to light.</summary>
    public static bool SystemPrefersDark()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                1);

            return value is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Swaps the merged theme dictionary. The windows use DynamicResource.</summary>
    public static void Apply(bool dark)
    {
        IsDark = dark;

        var app = Application.Current;
        if (app is null) return;

        var merged = app.Resources.MergedDictionaries;
        ResourceDictionary? previous = null;

        foreach (var dictionary in merged)
        {
            var source = dictionary.Source?.OriginalString;
            if (source is not null &&
                source.StartsWith(ThemeFolder, StringComparison.OrdinalIgnoreCase))
            {
                previous = dictionary;
                break;
            }
        }

        var theme = new ResourceDictionary
        {
            Source = new Uri(ThemeFolder + (dark ? "Dark.xaml" : "Light.xaml"), UriKind.Relative),
        };

        if (previous is null)
        {
            merged.Insert(0, theme);
        }
        else
        {
            var index = merged.IndexOf(previous);
            merged.RemoveAt(index);
            merged.Insert(index, theme);
        }
    }

    /// <summary>
    /// Asks Windows to draw the title bar dark. Safe to call before or after the
    /// window is shown; a failure (older Windows) is ignored.
    /// </summary>
    public static void UseDarkTitleBar(Window window, bool dark)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var value = dark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, DwmUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch
        {
            // Older Windows versions do not support the attribute.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int size);
}
