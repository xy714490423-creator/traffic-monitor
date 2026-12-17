using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;

namespace NetFlowGlass.Services;

public sealed class ProcessMetadataCache
{
    private readonly ConcurrentDictionary<int, (ProcessMetadata Meta, long TickCount)> _pidCache = new();
    private readonly ConcurrentDictionary<string, ProcessMetadata> _pathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImageSource> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImageSource _defaultAppIcon;
    private readonly ImageSource _invalidAppIcon;

    public ProcessMetadataCache()
    {
        _defaultAppIcon = CreateDefaultWindowIcon();
        _invalidAppIcon = CreateInvalidDocIcon();
    }

    public ImageSource DefaultAppIcon => _defaultAppIcon;

    public ProcessMetadata ResolvePid(int pid)
    {
        long now = Environment.TickCount64;
        if (_pidCache.TryGetValue(pid, out var cached) && (now - cached.TickCount) < 20_000)
        {
            return cached.Meta;
        }

        ProcessMetadata meta;
        if (pid == 0)
        {
            meta = new ProcessMetadata("sys:idle", "Idle", "系统空闲进程", "", AppCategory.SystemApp, _invalidAppIcon);
        }
        else if (pid == 4)
        {
            meta = new ProcessMetadata("sys:system", "System", "System", "", AppCategory.SystemApp, _invalidAppIcon);
        }
        else
        {
            string? exePath = IpHelperNative.TryGetProcessExecutablePath(pid);
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                meta = ResolveByPath(exePath, checkFileExists: false);
            }
            else
            {
                string procName = $"PID_{pid}";
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (!string.IsNullOrWhiteSpace(p.ProcessName))
                    {
                        procName = p.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            ? p.ProcessName
                            : p.ProcessName + ".exe";
                    }
                }
                catch
                {
                    // Process exited or protected
                }

                var cat = FormatUtils.ClassifyExecutable(procName, "", checkFileExists: false);
                string key = "name:" + procName.ToLowerInvariant();
                meta = new ProcessMetadata(key, procName, procName, "", cat, _defaultAppIcon);
            }
        }

        _pidCache[pid] = (meta, now);
        return meta;
    }

    public ProcessMetadata ResolveByPath(string exePath, bool checkFileExists)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new ProcessMetadata("name:unknown", "Unknown", "未知程序", "", AppCategory.InvalidApp, _invalidAppIcon);
        }

        if (!checkFileExists && _pathCache.TryGetValue(exePath, out var existing))
        {
            return existing;
        }

        string exeName = Path.GetFileName(exePath);
        if (string.IsNullOrWhiteSpace(exeName)) exeName = exePath;

        bool exists = File.Exists(exePath);
        var category = FormatUtils.ClassifyExecutable(exeName, exePath, checkFileExists: true);

        string displayName = exeName;
        if (exists)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                    displayName = vi.FileDescription.Trim();
                else if (!string.IsNullOrWhiteSpace(vi.ProductName))
                    displayName = vi.ProductName.Trim();
            }
            catch
            {
                // Ignore version info errors
            }
        }

        ImageSource icon = exists
            ? ExtractFrozenIcon(exePath)
            : (category == AppCategory.InvalidApp ? _invalidAppIcon : _defaultAppIcon);

        string appKey = "path:" + exePath.ToLowerInvariant();
        var meta = new ProcessMetadata(appKey, exeName, displayName, exePath, category, icon);
        if (exists)
        {
            _pathCache[exePath] = meta;
        }
        return meta;
    }

    public ProcessMetadata ResolveFromStored(string appKey, string exeName, string displayName, string exePath)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var resolved = ResolveByPath(exePath, checkFileExists: true);
            string finalDesc = !string.IsNullOrWhiteSpace(displayName) && resolved.DisplayName == resolved.ExeName
                ? displayName
                : resolved.DisplayName;
            return resolved with
            {
                AppKey = string.IsNullOrWhiteSpace(appKey) ? resolved.AppKey : appKey,
                DisplayName = finalDesc
            };
        }

        var cat = FormatUtils.ClassifyExecutable(exeName, "", checkFileExists: false);
        ImageSource icon = cat == AppCategory.InvalidApp ? _invalidAppIcon : _defaultAppIcon;
        return new ProcessMetadata(
            string.IsNullOrWhiteSpace(appKey) ? "name:" + exeName.ToLowerInvariant() : appKey,
            exeName,
            string.IsNullOrWhiteSpace(displayName) ? exeName : displayName,
            "",
            cat,
            icon);
    }

    private ImageSource ExtractFrozenIcon(string exePath)
    {
        if (_iconCache.TryGetValue(exePath, out var cached))
            return cached;

        try
        {
            var shinfo = new IpHelperNative.SHFILEINFO();
            IntPtr res = IpHelperNative.SHGetFileInfo(
                exePath,
                IpHelperNative.FILE_ATTRIBUTE_NORMAL,
                ref shinfo,
                (uint)Marshal.SizeOf<IpHelperNative.SHFILEINFO>(),
                IpHelperNative.SHGFI_ICON | IpHelperNative.SHGFI_LARGEICON);

            if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
            {
                try
                {
                    var bmp = Imaging.CreateBitmapSourceFromHIcon(
                        shinfo.hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    bmp.Freeze();
                    _iconCache[exePath] = bmp;
                    return bmp;
                }
                finally
                {
                    IpHelperNative.DestroyIcon(shinfo.hIcon);
                }
            }
        }
        catch
        {
            // Fallback below
        }

        _iconCache[exePath] = _defaultAppIcon;
        return _defaultAppIcon;
    }

    private static ImageSource CreateDefaultWindowIcon()
    {
        var group = new DrawingGroup();
        var outerBrush = new SolidColorBrush(Color.FromRgb(235, 242, 250));
        var headerBrush = new SolidColorBrush(Color.FromRgb(168, 184, 204));
        var innerBlue = new SolidColorBrush(Color.FromRgb(18, 126, 219));

        group.Children.Add(new GeometryDrawing(
            outerBrush,
            new Pen(new SolidColorBrush(Color.FromRgb(150, 165, 185)), 1),
            new RectangleGeometry(new Rect(2, 4, 28, 24), 3, 3)));
        group.Children.Add(new GeometryDrawing(
            headerBrush,
            null,
            new RectangleGeometry(new Rect(2, 4, 28, 5), 2, 2)));
        group.Children.Add(new GeometryDrawing(
            innerBlue,
            null,
            new RectangleGeometry(new Rect(8, 11, 16, 14), 1.5, 1.5)));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    private static ImageSource CreateInvalidDocIcon()
    {
        var group = new DrawingGroup();
        var paperBrush = new SolidColorBrush(Color.FromRgb(236, 239, 244));
        var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(170, 178, 190)), 1);
        group.Children.Add(new GeometryDrawing(
            paperBrush,
            borderPen,
            new RectangleGeometry(new Rect(5, 3, 22, 26), 2.5, 2.5)));
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }
}
