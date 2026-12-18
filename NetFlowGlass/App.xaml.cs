using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using NetFlowGlass.Interop;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;

namespace NetFlowGlass;

public partial class App : Application
{
    private const string MutexName = @"Local\TrafficMonitor_Glass_SingleInstance_Mutex";
    private const string WakeEventName = @"Local\TrafficMonitor_Glass_WakeMain_Event";
    private const string QuitEventName = @"Local\TrafficMonitor_Glass_Quit_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private EventWaitHandle? _quitEvent;
    private CancellationTokenSource? _wakeListenerCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (!e.Args.Any(a => string.Equals(a, "--hw-render", StringComparison.OrdinalIgnoreCase)))
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }

        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            int code = RunCliSelfTest();
            Shutdown(code);
            return;
        }

        bool noElevate = e.Args.Any(a => string.Equals(a, "--no-elevate", StringComparison.OrdinalIgnoreCase));
        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        int capIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--capture-ui", StringComparison.OrdinalIgnoreCase));
        bool isCaptureMode = capIdx >= 0 && capIdx + 1 < e.Args.Length;
        int capCapsuleIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--capture-capsule", StringComparison.OrdinalIgnoreCase));
        bool isCaptureCapsuleMode = capCapsuleIdx >= 0 && capCapsuleIdx + 1 < e.Args.Length;

        if (!isCaptureMode && !isCaptureCapsuleMode && !noElevate && !TrafficEngine.CheckIsAdministrator())
        {
            if (TryRelaunchAsAdministrator(e.Args))
            {
                Shutdown(0);
                return;
            }
        }

        if (!isCaptureMode && !isCaptureCapsuleMode)
        {
            _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                try
                {
                    using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                    existingWake.Set();
                }
                catch { }
                Shutdown(0);
                return;
            }
        }

        var store = new ConfigAndHistoryStore();
        var settings = store.GetSettings();
        ThemeManager.ApplyTheme(settings.IsDarkMode);

        if (isCaptureCapsuleMode)
        {
            string outPng = e.Args[capCapsuleIdx + 1];
            _ = CaptureCapsuleShowcaseAndExitAsync(store, outPng);
            return;
        }

        var metaCache = new ProcessMetadataCache();
        var engine = new TrafficEngine(store, metaCache);

        var mainWin = new MainWindow(store, metaCache, engine, startMinimized);
        MainWindow = mainWin;

        if (!isCaptureMode && !isCaptureCapsuleMode)
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
            _wakeListenerCts = new CancellationTokenSource();
            var token = _wakeListenerCts.Token;
            var handles = new WaitHandle[] { _wakeEvent, _quitEvent };
            Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    int signaled = WaitHandle.WaitAny(handles, 500);
                    if (signaled == 0)
                    {
                        Dispatcher.InvokeAsync(() => mainWin.BringToFrontFromTray());
                    }
                    else if (signaled == 1)
                    {
                        Dispatcher.InvokeAsync(() => mainWin.ExitApplicationCompletely());
                        break;
                    }
                }
            }, token);
        }

        engine.Start();

        if (!startMinimized)
        {
            if (isCaptureMode)
            {
                string outPng = e.Args[capIdx + 1];
                // Place a vivid dark indigo-blue backdrop behind MainWindow to simulate dark/colorful anime wallpaper!
                var bgBrush = new LinearGradientBrush(
                    Color.FromRgb(15, 23, 62),
                    Color.FromRgb(120, 30, 90),
                    35.0);
                var bgWall = new Window
                {
                    Tag = "SkipGlass",
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    Topmost = true,
                    Left = 60,
                    Top = 40,
                    Width = 1040,
                    Height = 700,
                    Background = bgBrush,
                };
                bgWall.Show();
                ThemeManager.ApplyTheme(false);

                mainWin.WindowStartupLocation = WindowStartupLocation.Manual;
                mainWin.Left = 110;
                mainWin.Top = 85;
                mainWin.Topmost = true;
                mainWin.Show();
                mainWin.Activate();
                _ = CaptureWindowAndExitAsync(mainWin, bgWall, store, outPng);
                return;
            }
            mainWin.Show();
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    private static void SaveHwndScreenshot(Window win, string path)
    {
        var hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var r))
        {
            int w = Math.Max(10, r.Right - r.Left);
            int h = Math.Max(10, r.Bottom - r.Top);
            using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.CopyFromScreen(r.Left, r.Top, 0, 0, new System.Drawing.Size(w, h));
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint pt);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int idx);

    private async Task CaptureCapsuleShowcaseAndExitAsync(ConfigAndHistoryStore store, string outPng)
    {
        var bgBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(138, 174, 224), 0.0));
        bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(64, 92, 168), 0.48));
        bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(26, 36, 72), 1.0));

        var bgWall = new Window
        {
            Tag = "SkipGlass",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            Left = 80,
            Top = 60,
            Width = 740,
            Height = 310,
            Background = bgBrush,
        };
        bgWall.Show();

        // 1. Day Mode — Stage 3: Expanded Dual-Chamber Glossy Capsule (228×56)
        ThemeManager.ApplyTheme(false);
        var capDayExpanded = new Views.FloatingSpeedWindow(store, () => { }, () => { })
        {
            Left = 95,
            Top = 65,
            Topmost = true,
        };
        capDayExpanded.Show();
        capDayExpanded.ForceStageForPreview(Views.FloatingDockSide.None, Views.FloatingCapsuleStage.ExpandedLarge, triFoldMode: true, previewOpacity: 0.90);
        capDayExpanded.UpdateMetrics(102_246, 358, 4_896_262_717, 1_524_713_390);

        // 2. Day Mode — Stage 2: Upright Vertical Digital Capsule (46×98)
        var capDayCollapsed = new Views.FloatingSpeedWindow(store, () => { }, () => { })
        {
            Left = 345,
            Top = 65,
            Topmost = true,
        };
        capDayCollapsed.Show();
        capDayCollapsed.ForceStageForPreview(Views.FloatingDockSide.Right, Views.FloatingCapsuleStage.CompactDigital, triFoldMode: true, previewOpacity: 0.90);
        capDayCollapsed.Left = 345;
        capDayCollapsed.Top = 65;
        capDayCollapsed.UpdateMetrics(632_000, 153_600, 183_500_800, 427_819_008);

        // 3. Day Mode — Stage 1: Tri-Fold Ultra-Slim 5-Tick Micro-Gauge (10×86)
        var capDayMicro = new Views.FloatingSpeedWindow(store, () => { }, () => { })
        {
            Left = 485,
            Top = 65,
            Topmost = true,
        };
        capDayMicro.Show();
        capDayMicro.ForceStageForPreview(Views.FloatingDockSide.Right, Views.FloatingCapsuleStage.MicroGauge, triFoldMode: true, previewOpacity: 0.90);
        capDayMicro.Left = 485;
        capDayMicro.Top = 65;
        capDayMicro.UpdateMetrics(3_800_000, 153_600, 183_500_800, 427_819_008);

        // 4. Night Mode — Stage 3: Expanded Obsidian Dual-Chamber Glossy Capsule (228×56)
        ThemeManager.ApplyTheme(true);
        var capNightExpanded = new Views.FloatingSpeedWindow(store, () => { }, () => { })
        {
            Left = 95,
            Top = 205,
            Topmost = true,
        };
        capNightExpanded.Show();
        capNightExpanded.ForceStageForPreview(Views.FloatingDockSide.None, Views.FloatingCapsuleStage.ExpandedLarge, triFoldMode: true, previewOpacity: 0.90);
        capNightExpanded.UpdateMetrics(6615, 276, 32_641_751_449, 1_224_065_679);

        // 5. Night Mode — Stage 2: Upright Vertical Digital Capsule (46×98)
        var capNightCollapsed = new Views.FloatingSpeedWindow(store, () => { }, () => { })
        {
            Left = 345,
            Top = 205,
            Topmost = true,
        };
        capNightCollapsed.Show();
        capNightCollapsed.ForceStageForPreview(Views.FloatingDockSide.Right, Views.FloatingCapsuleStage.CompactDigital, triFoldMode: true, previewOpacity: 0.90);
        capNightCollapsed.Left = 345;
        capNightCollapsed.Top = 205;
        capNightCollapsed.UpdateMetrics(2252, 2150, 32_641_751_449, 1_224_065_679);

        // 6. Night Mode — Stage 1: Tri-Fold Ultra-Slim 5-Tick Micro-Gauge (10×86)
        var capNightMicro = new Views.FloatingSpeedWindow(store, () => { }, () => { })
        {
            Left = 485,
            Top = 205,
            Topmost = true,
        };
        capNightMicro.Show();
        capNightMicro.ForceStageForPreview(Views.FloatingDockSide.Right, Views.FloatingCapsuleStage.MicroGauge, triFoldMode: true, previewOpacity: 0.90);
        capNightMicro.Left = 485;
        capNightMicro.Top = 205;
        capNightMicro.UpdateMetrics(14_500_000, 420_000, 32_641_751_449, 1_224_065_679);

        // Re-apply Day capsule shell & foreground resources to the Day windows so Day & Night render side-by-side cleanly
        capDayExpanded.ApplyCapsuleTheme(false);
        capDayCollapsed.ApplyCapsuleTheme(false);
        capDayMicro.ApplyCapsuleTheme(false);
        capNightExpanded.ApplyCapsuleTheme(true);
        capNightCollapsed.ApplyCapsuleTheme(true);
        capNightMicro.ApplyCapsuleTheme(true);
        ApplyPreviewForegrounds(capDayExpanded, isDark: false);
        ApplyPreviewForegrounds(capDayCollapsed, isDark: false);
        ApplyPreviewForegrounds(capDayMicro, isDark: false);
        ApplyPreviewForegrounds(capNightExpanded, isDark: true);
        ApplyPreviewForegrounds(capNightCollapsed, isDark: true);
        ApplyPreviewForegrounds(capNightMicro, isDark: true);
        capDayMicro.UpdateMetrics(3_800_000, 153_600, 183_500_800, 427_819_008);
        capNightMicro.UpdateMetrics(14_500_000, 420_000, 32_641_751_449, 1_224_065_679);

        await Task.Delay(650);
        await Dispatcher.InvokeAsync(() =>
        {
            SaveHwndScreenshot(bgWall, outPng);
            Environment.Exit(0);
        });
    }

    private static void ApplyPreviewForegrounds(Views.FloatingSpeedWindow w, bool isDark)
    {
        SolidColorBrush Make(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }
        w.Resources["WidgetSpeedBrush"] = Make(isDark ? "#3CD6C6" : "#0D9488");
        w.Resources["WidgetTotalBrush"] = Make(isDark ? "#FB7185" : "#E11D48");
        w.Resources["WidgetIconBrush"] = Make(isDark ? "#E2E8F0" : "#334155");
        w.Resources["UpSpeedBrush"] = Make(isDark ? "#F59E0B" : "#D97706");
        w.Resources["DownSpeedBrush"] = Make(isDark ? "#10D08E" : "#059669");
    }

    private async Task CaptureWindowAndExitAsync(MainWindow win, Window bgWall, ConfigAndHistoryStore store, string outPng)
    {
        await Task.Delay(700);
        await Dispatcher.InvokeAsync(() =>
        {
            var h = new WindowInteropHelper(win).Handle;
            GetWindowRect(h, out var wr);
            GetClientRect(h, out var cr);
            var pt = new NativePoint();
            ClientToScreen(h, ref pt);
            int st = GetWindowLong(h, -16);
            File.WriteAllText(outPng + ".diag.txt",
                $"STYLE=0x{st:X8}\nWinSize={wr.Right - wr.Left}x{wr.Bottom - wr.Top}\nClientSize={cr.Right - cr.Left}x{cr.Bottom - cr.Top}\nOffset=({pt.X - wr.Left},{pt.Y - wr.Top})\nWPF_Actual={win.ActualWidth}x{win.ActualHeight}\nRootBorder_Actual={((FrameworkElement)win.Content).ActualWidth}x{((FrameworkElement)win.Content).ActualHeight}");
            SaveHwndScreenshot(win, outPng);
            Environment.Exit(0);
        });
    }

    private static bool TryRelaunchAsAdministrator(string[] args)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            var forwarded = args.ToList();
            forwarded.Add("--no-elevate");
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.Join(" ", forwarded.Select(a => a.Contains(' ') ? $"\"{a}\"" : a)),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int RunCliSelfTest()
    {
        try
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "TrafficMonitor_SelfTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new ConfigAndHistoryStore(tmpDir);
                var cache = new ProcessMetadataCache();
                var conns = IpHelperNative.GetAllConnections();
                if (conns.Count == 0)
                    return 2;

                var firstMeta = cache.ResolvePid(conns[0].ProcessId);
                store.RecordTraffic(firstMeta.AppKey, firstMeta.ExeName, firstMeta.DisplayName, firstMeta.ExePath, 102400, 20480);
                store.FlushHistoryIfDirty();

                var hist = store.QueryHistory(DateOnly.FromDateTime(DateTime.Now), DateOnly.FromDateTime(DateTime.Now));
                if (hist.TotalDownload != 102400 || hist.TotalUpload != 20480)
                    return 3;

                if (!UpdateService.IsRemoteNewer("1.0.0", "1.1.0") || UpdateService.IsRemoteNewer("1.0.0", "1.0"))
                    return 4;

                Console.WriteLine($"SELF_TEST_OK: ActiveSockets={conns.Count}, SampleApp={firstMeta.ExeName}");
                return 0;
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SELF_TEST_FAIL: " + ex);
            return 1;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeListenerCts?.Cancel();
        _wakeEvent?.Dispose();
        _quitEvent?.Dispose();
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
