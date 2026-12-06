using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Loreforge.Services;

public enum AppTheme { System, Dark, Light }

/// <summary>Переключает тёмную/светлую палитру на лету и красит рамку окна Windows 11 под тему.</summary>
public static class ThemeService
{
    public static bool IsDark { get; private set; } = true;

    public static event Action? Changed;

    public static void Apply(AppTheme theme)
    {
        IsDark = theme switch
        {
            AppTheme.Dark => true,
            AppTheme.Light => false,
            _ => SystemPrefersDark(),
        };

        var dicts = Application.Current.Resources.MergedDictionaries;
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Loreforge;component/Themes/Colors.{(IsDark ? "Dark" : "Light")}.xaml"),
        };
        if (dicts.Count > 0 && dicts[0].Source?.OriginalString.Contains("Themes/Colors.") == true)
            dicts[0] = palette;
        else
            dicts.Insert(0, palette);

        foreach (Window w in Application.Current.Windows)
            StyleWindowFrame(w);

        Changed?.Invoke();
    }

    public static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return true; }
    }

    public static Brush Brush(string key) =>
        Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;

    // ───────── Рамка окна (DWM, Windows 11) ─────────

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;

    public static void StyleWindowFrame(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        try
        {
            var dark = IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            var round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            if (Brush("LineStrong") is SolidColorBrush line)
            {
                var c = line.Color;
                var colorRef = c.R | (c.G << 8) | (c.B << 16);
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
            }
            if (Brush("Bg1") is SolidColorBrush bg)
            {
                var c = bg.Color;
                var colorRef = c.R | (c.G << 8) | (c.B << 16);
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref colorRef, sizeof(int));
            }
        }
        catch { /* Windows 10: атрибуты не поддерживаются — не страшно */ }
    }
}
