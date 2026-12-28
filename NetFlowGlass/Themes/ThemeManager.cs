using System.Windows;
using System.Windows.Media;
using NetFlowGlass.Interop;

namespace NetFlowGlass.Themes;

public static class ThemeManager
{
    // Single source of truth guarantees 100% key parity across Dark and Light dictionaries
    private static readonly (string Key, string DarkHex, string LightHex)[] Palette =
    {
        ("WindowTintBrush", "#B8131720", "#C2F4F7FC"),
        ("DialogTintBrush", "#E0171C27", "#ECF7FAFF"),
        ("TitleBarBrush", "#00000000", "#00000000"),
        ("SurfaceCardBrush", "#581F2635", "#88FFFFFF"),
        ("TableHeaderBrush", "#8C252D3D", "#B0E4ECF7"),
        ("RowHoverBrush", "#4837445C", "#66D4E2F4"),
        ("RowAltBrush", "#201A2130", "#38FFFFFF"),
        ("SubRowBgBrush", "#780E121A", "#88EBF1FA"),
        ("FooterBarBrush", "#5510141D", "#68E6EEF8"),
        ("InputBgBrush", "#78181E2B", "#C8FFFFFF"),
        ("PopupBgBrush", "#F41B212F", "#FCFFFFFF"),
        ("GlassBorderBrush", "#2EFFFFFF", "#4494A3B8"),
        ("DividerBrush", "#1FFFFFFF", "#2464748B"),
        ("ScrollThumbBrush", "#4A94A3B8", "#4864748B"),
        ("ScrollThumbHoverBrush", "#88CBD5E1", "#80475569"),

        ("PrimaryTextBrush", "#F1F5F9", "#0F172A"),
        ("SecondaryTextBrush", "#94A3B8", "#475569"),
        ("MutedTextBrush", "#64748B", "#64748B"),

        ("AccentBrush", "#F59E0B", "#D97706"),
        ("AccentHoverBrush", "#FBBF24", "#B45309"),
        ("AccentSoftBgBrush", "#2EF59E0B", "#22D97706"),
        ("DownSpeedBrush", "#10D08E", "#059669"),
        ("UpSpeedBrush", "#F59E0B", "#D97706"),
        ("DangerBrush", "#F87171", "#DC2626"),
        ("SuccessBrush", "#10D08E", "#059669"),

        ("WidgetTintBrush", "#D818202E", "#E2F4F8FE"),
        ("WidgetSpeedBrush", "#3CD6C6", "#0D9488"),
        ("WidgetTotalBrush", "#FB7185", "#E11D48"),
        ("WidgetIconBrush", "#E2E8F0", "#334155"),
    };

    private static ResourceDictionary? _darkDictionary;
    private static ResourceDictionary? _lightDictionary;
    private static ResourceDictionary? _activeThemeDict;
    private static bool _initialized;

    public static bool CurrentIsDark { get; private set; } = true;

    public static void ApplyTheme(bool isDark)
    {
        var app = Application.Current;
        if (app == null)
        {
            CurrentIsDark = isDark;
            return;
        }

        var merged = app.Resources.MergedDictionaries;
        if (_initialized && CurrentIsDark == isDark &&
            _activeThemeDict != null && merged.Contains(_activeThemeDict))
        {
            return;
        }

        CurrentIsDark = isDark;
        var targetDict = isDark ? GetDarkDictionary() : GetLightDictionary();

        if (_activeThemeDict != null)
        {
            int idx = merged.IndexOf(_activeThemeDict);
            if (idx >= 0)
            {
                merged[idx] = targetDict;
            }
            else
            {
                merged.Insert(0, targetDict);
            }
        }
        else if (merged.Count > 0 && merged[0].Contains("WindowTintBrush"))
        {
            // Atomically replace the bootstrap theme dictionary from App.xaml
            merged[0] = targetDict;
        }
        else
        {
            merged.Insert(0, targetDict);
        }

        _activeThemeDict = targetDict;
        _initialized = true;

        foreach (Window win in app.Windows)
        {
            if (Equals(win.Tag, "SkipGlass")) continue;
            if (win is Views.FloatingSpeedWindow floatWin)
            {
                floatWin.ApplyCapsuleTheme(isDark);
                continue;
            }
            DwmBackdropHelper.ApplyFrostedGlass(win, isDark, smallCorners: false);
        }
    }

    private static ResourceDictionary GetDarkDictionary()
        => _darkDictionary ??= BuildThemeDictionary(isDark: true);

    private static ResourceDictionary GetLightDictionary()
        => _lightDictionary ??= BuildThemeDictionary(isDark: false);

    private static ResourceDictionary BuildThemeDictionary(bool isDark)
    {
        var dict = new ResourceDictionary();
        foreach (var (key, darkHex, lightHex) in Palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(isDark ? darkHex : lightHex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            dict[key] = brush;
        }
        return dict;
    }
}
