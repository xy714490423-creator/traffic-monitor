using System.Windows;
using System.Windows.Media;
using NetFlowGlass.Interop;

namespace NetFlowGlass.Themes;

public static class ThemeManager
{
    public static bool CurrentIsDark { get; private set; } = true;

    public static void ApplyTheme(bool isDark)
    {
        CurrentIsDark = isDark;
        var res = Application.Current.Resources;

        if (isDark)
        {
            // Night Mode — Deep Frosted Obsidian Acrylic (Seamless Top-to-Bottom)
            SetBrush(res, "WindowTintBrush", "#B8131720");
            SetBrush(res, "DialogTintBrush", "#E0171C27");
            SetBrush(res, "TitleBarBrush", "#00000000");
            SetBrush(res, "SurfaceCardBrush", "#581F2635");
            SetBrush(res, "TableHeaderBrush", "#8C252D3D");
            SetBrush(res, "RowHoverBrush", "#4837445C");
            SetBrush(res, "RowAltBrush", "#201A2130");
            SetBrush(res, "SubRowBgBrush", "#780E121A");
            SetBrush(res, "FooterBarBrush", "#5510141D");
            SetBrush(res, "InputBgBrush", "#78181E2B");
            SetBrush(res, "PopupBgBrush", "#F41B212F");
            SetBrush(res, "GlassBorderBrush", "#2EFFFFFF");
            SetBrush(res, "DividerBrush", "#1FFFFFFF");
            SetBrush(res, "ScrollThumbBrush", "#4A94A3B8");
            SetBrush(res, "ScrollThumbHoverBrush", "#88CBD5E1");

            SetBrush(res, "PrimaryTextBrush", "#F1F5F9");
            SetBrush(res, "SecondaryTextBrush", "#94A3B8");
            SetBrush(res, "MutedTextBrush", "#64748B");

            SetBrush(res, "AccentBrush", "#F59E0B");
            SetBrush(res, "AccentHoverBrush", "#FBBF24");
            SetBrush(res, "AccentSoftBgBrush", "#2EF59E0B");
            SetBrush(res, "DownSpeedBrush", "#10D08E");
            SetBrush(res, "UpSpeedBrush", "#F59E0B");
            SetBrush(res, "DangerBrush", "#F87171");
            SetBrush(res, "SuccessBrush", "#10D08E");

            SetBrush(res, "WidgetTintBrush", "#D818202E");
            SetBrush(res, "WidgetSpeedBrush", "#3CD6C6");
            SetBrush(res, "WidgetTotalBrush", "#FB7185");
            SetBrush(res, "WidgetIconBrush", "#E2E8F0");
        }
        else
        {
            // Day Mode — Ice Crystal Frosted Acrylic (Seamless Top-to-Bottom, No Top Grey Strip!)
            SetBrush(res, "WindowTintBrush", "#C2F4F7FC");
            SetBrush(res, "DialogTintBrush", "#ECF7FAFF");
            SetBrush(res, "TitleBarBrush", "#00000000");
            SetBrush(res, "SurfaceCardBrush", "#88FFFFFF");
            SetBrush(res, "TableHeaderBrush", "#B0E4ECF7");
            SetBrush(res, "RowHoverBrush", "#66D4E2F4");
            SetBrush(res, "RowAltBrush", "#38FFFFFF");
            SetBrush(res, "SubRowBgBrush", "#88EBF1FA");
            SetBrush(res, "FooterBarBrush", "#68E6EEF8");
            SetBrush(res, "InputBgBrush", "#C8FFFFFF");
            SetBrush(res, "PopupBgBrush", "#FCFFFFFF");
            SetBrush(res, "GlassBorderBrush", "#4494A3B8");
            SetBrush(res, "DividerBrush", "#2464748B");
            SetBrush(res, "ScrollThumbBrush", "#4864748B");
            SetBrush(res, "ScrollThumbHoverBrush", "#80475569");

            SetBrush(res, "PrimaryTextBrush", "#0F172A");
            SetBrush(res, "SecondaryTextBrush", "#475569");
            SetBrush(res, "MutedTextBrush", "#64748B");

            SetBrush(res, "AccentBrush", "#D97706");
            SetBrush(res, "AccentHoverBrush", "#B45309");
            SetBrush(res, "AccentSoftBgBrush", "#22D97706");
            SetBrush(res, "DownSpeedBrush", "#059669");
            SetBrush(res, "UpSpeedBrush", "#D97706");
            SetBrush(res, "DangerBrush", "#DC2626");
            SetBrush(res, "SuccessBrush", "#059669");

            SetBrush(res, "WidgetTintBrush", "#E2F4F8FE");
            SetBrush(res, "WidgetSpeedBrush", "#0D9488");
            SetBrush(res, "WidgetTotalBrush", "#E11D48");
            SetBrush(res, "WidgetIconBrush", "#334155");
        }

        foreach (Window win in Application.Current.Windows)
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

    private static void SetBrush(ResourceDictionary dict, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        dict[key] = brush;
    }
}
