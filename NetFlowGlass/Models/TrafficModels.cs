using System.IO;
using System.Windows.Media;

namespace NetFlowGlass.Models;

public enum AppCategory
{
    ThirdParty = 0,
    SystemApp = 1,
    InvalidApp = 2,
}

public static class AppCategoryExtensions
{
    public static string ToDisplayText(this AppCategory cat) => cat switch
    {
        AppCategory.ThirdParty => "第三方程序",
        AppCategory.SystemApp => "系统程序",
        AppCategory.InvalidApp => "无效程序",
        _ => "第三方程序",
    };
}

public sealed class SpeedLimitRule
{
    public string Id { get; set; } = "";
    public string ExeName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ExePath { get; set; } = "";
    public bool MatchByFileName { get; set; } = true;
    public long DownloadLimitBytesPerSec { get; set; }
    public long UploadLimitBytesPerSec { get; set; }
    public bool IsBlocked { get; set; }
    public bool Enabled { get; set; } = true;

    public static string ComputeId(string exeName, string exePath, bool matchByFileName)
    {
        if (matchByFileName || string.IsNullOrWhiteSpace(exePath))
        {
            return "name:" + exeName.Trim().ToLowerInvariant();
        }
        return "path:" + exePath.Trim().ToLowerInvariant();
    }

    public bool Matches(string exeName, string exePath)
    {
        if (!Enabled) return false;
        if (MatchByFileName || string.IsNullOrWhiteSpace(ExePath))
        {
            return string.Equals(ExeName, exeName, StringComparison.OrdinalIgnoreCase);
        }
        return !string.IsNullOrWhiteSpace(exePath) &&
               string.Equals(ExePath, exePath, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class DailyAppTrafficEntry
{
    public string AppKey { get; set; } = "";
    public string ExeName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ExePath { get; set; } = "";
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
}

public sealed class AppSettings
{
    public bool IsDarkMode { get; set; } = true;
    public bool EngineEnabled { get; set; } = true;
    public bool ShowFloatingWidget { get; set; } = false;
    public double FloatingLeft { get; set; } = -1;
    public double FloatingTop { get; set; } = -1;
    // 0 = None, 1 = Left, 2 = Right, 3 = Top
    public int FloatingDockEdge { get; set; } = 0;
    public bool FloatingPinExpanded { get; set; } = false;
    public bool FloatingTriFoldMode { get; set; } = true;
    public double FloatingOpacity { get; set; } = 0.86;
    public bool HideLocalConnections { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
}

public sealed record ProcessMetadata(
    string AppKey,
    string ExeName,
    string DisplayName,
    string ExePath,
    AppCategory Category,
    ImageSource? Icon);

public static class FormatUtils
{
    public static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0B/s";
        if (bytesPerSec < 1024) return $"{bytesPerSec}B/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024.0) return $"{kb:F1}KB/s";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb:F1}MB/s";
        double gb = mb / 1024.0;
        return $"{gb:F2}GB/s";
    }

    /// <summary>
    /// Compact speed format for the Floating Widget (e.g. "0.0KB", "42.3KB", "12.8MB") matching user's reference style.
    /// </summary>
    public static string FormatWidgetSpeed(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0.0KB";
        if (bytesPerSec < 1024)
        {
            double subKb = bytesPerSec / 1024.0;
            return subKb < 0.05 ? $"{bytesPerSec}B" : $"{subKb:F2}KB";
        }
        double kb = bytesPerSec / 1024.0;
        if (kb < 100.0) return $"{kb:F2}KB";
        if (kb < 1024.0) return $"{kb:F1}KB";
        double mb = kb / 1024.0;
        if (mb < 100.0) return $"{mb:F2}MB";
        if (mb < 1024.0) return $"{mb:F1}MB";
        double gb = mb / 1024.0;
        return $"{gb:F2}GB";
    }

    /// <summary>
    /// Ultra-compact speed format for the edge-docked collapsed pill (e.g. "0B", "42K", "9.5M").
    /// </summary>
    public static string FormatCompactDockSpeed(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "0B";
        if (bytesPerSec < 1000) return $"{bytesPerSec}B";
        double kb = bytesPerSec / 1024.0;
        if (kb < 10.0) return $"{kb:F1}K";
        if (kb < 1000.0) return $"{kb:F0}K";
        double mb = kb / 1024.0;
        if (mb < 10.0) return $"{mb:F1}M";
        if (mb < 1000.0) return $"{mb:F0}M";
        double gb = mb / 1024.0;
        return $"{gb:F1}G";
    }

    public static string FormatWidgetTotalBytes(long bytes)
    {
        if (bytes <= 0) return "0.0KB";
        if (bytes < 1024) return $"{bytes}B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return kb >= 100 ? $"{kb:F0}KB" : $"{kb:F1}KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return mb >= 100 ? $"{mb:F0}MB" : $"{mb:F1}MB";
        double gb = mb / 1024.0;
        if (gb < 100.0) return $"{gb:F2}GB";
        if (gb < 1024.0) return $"{gb:F1}GB";
        double tb = gb / 1024.0;
        return $"{tb:F2}TB";
    }

    /// <summary>
    /// Maps live byte/sec throughput onto a 0..5 logarithmic 5-tick micro-capsule scale.
    /// Sensitive enough to flag 50~200 KB/s background uploads (2 ticks) while spanning up to 10+ MB/s (5 ticks).
    /// </summary>
    public static int ComputeGaugeTickCount(long bytesPerSec)
    {
        if (bytesPerSec < 512) return 0;
        if (bytesPerSec < 32L * 1024L) return 1;
        if (bytesPerSec < 256L * 1024L) return 2;
        if (bytesPerSec < 1536L * 1024L) return 3;
        if (bytesPerSec < 10L * 1024L * 1024L) return 4;
        return 5;
    }

    /// <summary>
    /// Computes per-tick opacity [0..1] for tick index 0..4 (0 = closest to center waist, 4 = outermost tip),
    /// providing smooth intra-bracket brightness modulation on the highest active tick.
    /// </summary>
    public static double ComputeGaugeTickOpacity(long bytesPerSec, int tickIndex, double unlitOpacity = 0.18)
    {
        ReadOnlySpan<long> thresholds = stackalloc long[]
        {
            512L,
            32L * 1024L,
            256L * 1024L,
            1536L * 1024L,
            10L * 1024L * 1024L,
            50L * 1024L * 1024L,
        };

        if (tickIndex < 0 || tickIndex >= 5) return unlitOpacity;
        long low = thresholds[tickIndex];
        if (bytesPerSec < low) return unlitOpacity;

        long high = thresholds[tickIndex + 1];
        if (bytesPerSec >= high) return 1.0;

        double logLow = Math.Log(low);
        double logHigh = Math.Log(high);
        double ratio = Math.Clamp((Math.Log(Math.Max(low, bytesPerSec)) - logLow) / (logHigh - logLow), 0.0, 1.0);
        return 0.62 + 0.38 * ratio;
    }

    public static string FormatLimit(long bytesPerSec)
    {
        if (bytesPerSec <= 0) return "无限制";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024.0) return $"{kb:F1}KB/s";
        double mb = kb / 1024.0;
        return $"{mb:F1}MB/s";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0B";
        if (bytes < 1024) return $"{bytes}B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return kb >= 100 ? $"{kb:F0}KB" : $"{kb:F1}KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return mb >= 100 ? $"{mb:F0}MB" : $"{mb:F1}MB";
        double gb = mb / 1024.0;
        if (gb < 1024.0) return $"{gb:F1}GB";
        double tb = gb / 1024.0;
        return $"{tb:F2}TB";
    }

    public static AppCategory ClassifyExecutable(string exeName, string exePath, bool checkFileExists = false)
    {
        if (string.Equals(exeName, "System", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "Idle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "Registry", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "MemCompression", StringComparison.OrdinalIgnoreCase))
        {
            return AppCategory.SystemApp;
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            if (checkFileExists && !File.Exists(exePath))
            {
                return AppCategory.InvalidApp;
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir) &&
                exePath.StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
            {
                return AppCategory.SystemApp;
            }

            if (exePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                return AppCategory.InvalidApp;
            }
        }
        else if (exeName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return AppCategory.InvalidApp;
        }

        return AppCategory.ThirdParty;
    }

    public static bool IsNonThrottlableKernelProcess(string exeName, string? appKey = null)
    {
        if (!string.IsNullOrWhiteSpace(appKey) &&
            (string.Equals(appKey, "sys:idle", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(appKey, "sys:system", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return string.Equals(exeName, "Idle", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(exeName, "System", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCriticalSystemOrSecurityApp(string exeName, AppCategory category)
    {
        if (category == AppCategory.SystemApp) return true;
        string lower = exeName.ToLowerInvariant();
        return lower is "avp.exe" or "avpui.exe" or "ksde.exe" or "ksdeui.exe"
            or "msmpeng.exe" or "nissrv.exe" or "lsass.exe" or "services.exe"
            or "svchost.exe" or "wininit.exe" or "csrss.exe" or "system";
    }
}
