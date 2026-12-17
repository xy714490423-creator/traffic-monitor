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

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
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

        if (!isCaptureMode && !noElevate && !TrafficEngine.CheckIsAdministrator())
        {
            if (TryRelaunchAsAdministrator(e.Args))
            {
                Shutdown(0);
                return;
            }
        }

        if (!isCaptureMode)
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

        var metaCache = new ProcessMetadataCache();
        var engine = new TrafficEngine(store, metaCache);

        var mainWin = new MainWindow(store, metaCache, engine, startMinimized);
        MainWindow = mainWin;

        if (!isCaptureMode)
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeListenerCts = new CancellationTokenSource();
            var token = _wakeListenerCts.Token;
            Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (_wakeEvent.WaitOne(500))
                    {
                        Dispatcher.InvokeAsync(() => mainWin.BringToFrontFromTray());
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
                mainWin.Topmost = true;
                mainWin.Show();
                mainWin.Activate();
                _ = CaptureWindowAndExitAsync(mainWin, store, outPng);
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

    private async Task CaptureWindowAndExitAsync(MainWindow win, ConfigAndHistoryStore store, string outPng)
    {
        await Task.Delay(1400);
        await Dispatcher.InvokeAsync(() =>
        {
            SaveHwndScreenshot(win, outPng);
        });

        // Also capture the redesigned dual-column & edge-collapsed floating widget!
        Views.FloatingSpeedWindow? floatWin = null;
        await Dispatcher.InvokeAsync(() =>
        {
            floatWin = new Views.FloatingSpeedWindow(store, () => { }, () => { });
            floatWin.ForceVisualModeForPreview(Views.FloatingDockSide.None, collapsed: false);
            floatWin.Left = 180;
            floatWin.Top = 180;
            floatWin.Show();
            floatWin.UpdateMetrics(6615, 276, 32_641_751_449L, 1_224_065_679L);
        });
        await Task.Delay(450);
        await Dispatcher.InvokeAsync(() =>
        {
            if (floatWin != null)
                SaveHwndScreenshot(floatWin, outPng + ".float_expanded.png");
            floatWin?.ForceVisualModeForPreview(Views.FloatingDockSide.Right, collapsed: true);
        });
        await Task.Delay(350);
        await Dispatcher.InvokeAsync(() =>
        {
            if (floatWin != null)
                SaveHwndScreenshot(floatWin, outPng + ".float_docked.png");
            floatWin?.Close();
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
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
