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

    public static string ComputeId(string? exeName, string? exePath, bool matchByFileName)
    {
        string safeName = (exeName ?? "").Trim();
        string safePath = (exePath ?? "").Trim();
        if (matchByFileName)
        {
            return "name:" + safeName.ToLowerInvariant();
        }
        return "path:" + (string.IsNullOrWhiteSpace(safePath) ? safeName : safePath).ToLowerInvariant();
    }

    public bool Matches(string? exeName, string? exePath)
    {
        if (!Enabled) return false;

        string targetName = (exeName ?? "").Trim();
        string targetPath = (exePath ?? "").Trim();
        string ruleName = (ExeName ?? "").Trim();
        string rulePath = (ExePath ?? "").Trim();

        if (MatchByFileName)
        {
            return !string.IsNullOrWhiteSpace(ruleName) &&
                   !string.IsNullOrWhiteSpace(targetName) &&
                   string.Equals(ruleName, targetName, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(rulePath) &&
               !string.IsNullOrWhiteSpace(targetPath) &&
               string.Equals(rulePath, targetPath, StringComparison.OrdinalIgnoreCase);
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
    public bool HasSavedFloatingPosition { get; set; } = false;
    public bool FloatingPositionIsPhysicalPx { get; set; } = false;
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
        if (kb < 9.95) return $"{kb:F1}K";
        if (kb < 999.5) return $"{kb:F0}K";
        double mb = kb / 1024.0;
        if (mb < 9.95) return $"{mb:F1}M";
        if (mb < 999.5) return $"{mb:F0}M";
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

    public static AppCategory ClassifyExecutable(
        string? exeName,
        string? exePath,
        bool checkFileExists = false,
        bool? knownFileExists = null)
    {
        string safeName = (exeName ?? "").Trim();
        string safePath = (exePath ?? "").Trim();

        if (string.Equals(safeName, "System", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(safeName, "Idle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(safeName, "Registry", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(safeName, "MemCompression", StringComparison.OrdinalIgnoreCase))
        {
            return AppCategory.SystemApp;
        }

        if (safeName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            safePath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            return AppCategory.InvalidApp;
        }

        if (!string.IsNullOrWhiteSpace(safePath))
        {
            bool fileMissing = knownFileExists.HasValue
                ? !knownFileExists.Value
                : (checkFileExists && !File.Exists(safePath));
            if (fileMissing)
            {
                return AppCategory.InvalidApp;
            }

            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                string winDirPrefix = winDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                string normalizedPath = safePath.Replace('/', Path.DirectorySeparatorChar);
                if (normalizedPath.StartsWith(winDirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return AppCategory.SystemApp;
                }
            }
        }

        return AppCategory.ThirdParty;
    }

    public static bool IsNonThrottlableKernelProcess(string? exeName, string? appKey = null)
    {
        if (!string.IsNullOrWhiteSpace(appKey) &&
            (string.Equals(appKey, "sys:idle", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(appKey, "sys:system", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string safeName = (exeName ?? "").Trim();
        return string.Equals(safeName, "Idle", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(safeName, "System", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCriticalSystemOrSecurityApp(string? exeName, AppCategory category)
    {
        if (category == AppCategory.SystemApp) return true;
        string lower = (exeName ?? "").Trim().ToLowerInvariant();
        return lower is "avp.exe" or "avpui.exe" or "ksde.exe" or "ksdeui.exe"
            or "msmpeng.exe" or "nissrv.exe" or "lsass.exe" or "services.exe"
            or "svchost.exe" or "wininit.exe" or "csrss.exe" or "system"
            or "hipsdaemon.exe" or "hipsmain.exe" or "hipstray.exe" or "hrfw.exe";
    }
}
