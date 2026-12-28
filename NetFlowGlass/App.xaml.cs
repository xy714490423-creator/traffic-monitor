using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

    private const uint ASFW_ANY = 0xFFFFFFFF;
    private const uint SDDL_REVISION_1 = 1;
    private const int SE_KERNEL_OBJECT = 6;
    private const uint LABEL_SECURITY_INFORMATION = 0x00000010;
    private const string MediumIntegritySddl = "S:(ML;;NW;;;ME)";

    private readonly object _ipcLock = new();
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private EventWaitHandle? _quitEvent;
    private CancellationTokenSource? _wakeListenerCts;
    private Task? _wakeListenerTask;
    private volatile bool _pendingWakeFromIpc;
    private volatile bool _pendingQuitFromIpc;

    private ConfigAndHistoryStore? _store;
    private ProcessMetadataCache? _metaCache;
    private TrafficEngine? _engine;
    private MainWindow? _mainWindow;

    static App()
    {
        try
        {
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (!e.Args.Any(a => string.Equals(a, "--hw-render", StringComparison.OrdinalIgnoreCase)))
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }

        base.OnStartup(e);

        RegisterCrashAndShutdownHandlers();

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

        if (!isCaptureMode && !isCaptureCapsuleMode)
        {
            // Wait for parent PID during elevation relaunch before probing IPC or acquiring mutex
            WaitForParentExitIfRequested(e.Args);

            // Probe existing instance's Medium-IL wake event BEFORE prompting UAC (zero redundant UAC!)
            if (TrySignalExistingInstanceWake())
            {
                Shutdown(0);
                return;
            }

            if (!noElevate && !TrafficEngine.CheckIsAdministrator())
            {
                if (TryRelaunchAsAdministrator(e.Args))
                {
                    Shutdown(0);
                    return;
                }
            }

            if (!CreateSingleInstanceMutex())
            {
                if (!TrySignalExistingInstanceWake())
                {
                    Thread.Sleep(80);
                    TrySignalExistingInstanceWake();
                }
                Shutdown(0);
                return;
            }

            // Start listening on Medium-IL wake/quit events immediately after acquiring the mutex
            // so cold-boot initialization has zero IPC dead zone.
            StartSplitTokenWakeListener();
        }
        else
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        _store = new ConfigAndHistoryStore();
        var settings = _store.GetSettings();
        ThemeManager.ApplyTheme(settings.IsDarkMode);

        if (isCaptureCapsuleMode)
        {
            string outPng = e.Args[capCapsuleIdx + 1];
            _ = CaptureCapsuleShowcaseAndExitAsync(_store, outPng);
            return;
        }

        _metaCache = new ProcessMetadataCache();
        _engine = new TrafficEngine(_store, _metaCache);

        if (_pendingWakeFromIpc)
        {
            startMinimized = false;
        }

        _mainWindow = new MainWindow(_store, _metaCache, _engine, startMinimized && !isCaptureMode);
        MainWindow = _mainWindow;

        if (_pendingQuitFromIpc)
        {
            _pendingQuitFromIpc = false;
            _mainWindow.ExitApplicationCompletely();
            return;
        }

        bool wakeFromIpc = false;
        if (_pendingWakeFromIpc)
        {
            _pendingWakeFromIpc = false;
            startMinimized = false;
            wakeFromIpc = true;
        }

        _engine.Start();

        if (isCaptureMode)
        {
            string outPng = e.Args[capIdx + 1];
            _ = CaptureWindowAndExitAsync(_mainWindow, _store, outPng);
            return;
        }

        if (!startMinimized)
        {
            if (wakeFromIpc)
            {
                _mainWindow.BringToFrontFromTray();
            }
            else
            {
                _mainWindow.Show();
            }
        }
    }

    private void RegisterCrashAndShutdownHandlers()
    {
        SessionEnding += (_, _) =>
        {
            // Flush history on WM_QUERYENDSESSION, but NEVER dispose _engine here so cancelling OS shutdown keeps monitoring alive
            try { _store?.FlushHistoryIfDirty(); } catch { }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, _) => EmergencyCleanupOnFatalCrash();

        DispatcherUnhandledException += (_, _) => EmergencyCleanupOnFatalCrash();

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            try { _store?.FlushHistoryIfDirty(); } catch { }
            bool isFatal = args.Exception.Flatten().InnerExceptions.Any(ex =>
                ex is OutOfMemoryException or AccessViolationException or StackOverflowException);
            if (isFatal)
            {
                EmergencyCleanupOnFatalCrash();
            }
            else
            {
                args.SetObserved();
            }
        };
    }

    private void EmergencyCleanupOnFatalCrash()
    {
        // Close WinDivert handles immediately before WER freezes the crashing process so the PC's internet never blackholes
        try { _engine?.Dispose(); } catch { }
        try { _store?.FlushHistoryIfDirty(); } catch { }
    }

    private static void WaitForParentExitIfRequested(string[] args)
    {
        int idx = Array.FindIndex(args, a => string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= args.Length) return;
        if (!int.TryParse(args[idx + 1], out int pid) || pid <= 0 || pid == Environment.ProcessId) return;

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.WaitForExit(5000);
            }
        }
        catch
        {
            // Parent process already exited or is inaccessible
        }
    }

    private static bool TrySignalExistingInstanceWake()
    {
        try
        {
            if (EventWaitHandleAcl.TryOpenExisting(WakeEventName, EventWaitHandleRights.Modify, out var wake) && wake != null)
            {
                using (wake)
                {
                    AllowSetForegroundWindow(ASFW_ANY);
                    wake.Set();
                    return true;
                }
            }
        }
        catch
        {
            // No existing wake event or inaccessible
        }
        return false;
    }

    private bool CreateSingleInstanceMutex()
    {
        bool createdNew;
        Mutex? mutex = null;
        try
        {
            var security = BuildMutexSecurity();
            mutex = MutexAcl.Create(initiallyOwned: true, name: MutexName, out createdNew, mutexSecurity: security);
        }
        catch (UnauthorizedAccessException)
        {
            // Elevated High-IL instance owns the mutex; treat access-denied as already running
            createdNew = false;
        }

        if (!createdNew)
        {
            try { mutex?.Dispose(); } catch { }
            return false;
        }

        lock (_ipcLock)
        {
            _singleInstanceMutex = mutex;
            _ownsSingleInstanceMutex = true;
        }
        return true;
    }

    private void StartSplitTokenWakeListener()
    {
        EventWaitHandle? wakeEvent = null;
        EventWaitHandle? quitEvent = null;
        CancellationTokenSource? cts = null;
        try
        {
            var eventSecurity = BuildEventSecurity();
            wakeEvent = EventWaitHandleAcl.Create(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: WakeEventName,
                out _,
                eventSecurity: eventSecurity);
            quitEvent = EventWaitHandleAcl.Create(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: QuitEventName,
                out _,
                eventSecurity: eventSecurity);

            // Lower Mandatory Integrity Label to Medium so non-elevated second launches can signal an elevated instance
            TrySetMediumIntegrityLabel(wakeEvent.SafeWaitHandle);
            TrySetMediumIntegrityLabel(quitEvent.SafeWaitHandle);

            cts = new CancellationTokenSource();
            var token = cts.Token;
            var handles = new WaitHandle[] { wakeEvent, quitEvent, token.WaitHandle };

            Task listenerTask = Task.Run(() =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        int signaled = WaitHandle.WaitAny(handles);
                        if (signaled == 0)
                        {
                            _pendingWakeFromIpc = true;
                            Dispatcher.InvokeAsync(() =>
                            {
                                var mw = _mainWindow;
                                if (mw == null)
                                {
                                    _pendingWakeFromIpc = true;
                                    return;
                                }
                                if (_pendingWakeFromIpc)
                                {
                                    _pendingWakeFromIpc = false;
                                    mw.BringToFrontFromTray();
                                }
                            });
                        }
                        else if (signaled == 1)
                        {
                            _pendingQuitFromIpc = true;
                            Dispatcher.InvokeAsync(() =>
                            {
                                var mw = _mainWindow;
                                if (mw == null)
                                {
                                    _pendingQuitFromIpc = true;
                                    return;
                                }
                                if (_pendingQuitFromIpc)
                                {
                                    _pendingQuitFromIpc = false;
                                    mw.ExitApplicationCompletely();
                                }
                            });
                            break;
                        }
                        else
                        {
                            break;
                        }
                    }
                }
                catch (ObjectDisposedException) { }
                catch (AbandonedMutexException) { }
                catch { }
            });

            lock (_ipcLock)
            {
                _wakeEvent = wakeEvent;
                _quitEvent = quitEvent;
                _wakeListenerCts = cts;
                _wakeListenerTask = listenerTask;
            }
        }
        catch
        {
            try { cts?.Dispose(); } catch { }
            try { quitEvent?.Dispose(); } catch { }
            try { wakeEvent?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Releases the single-instance mutex and stops the wake/quit listener cleanly before
    /// relaunching an elevated instance (safe and idempotent if the user cancels UAC).
    /// </summary>
    public void ReleaseSingleInstanceForRelaunch()
    {
        ReleaseSingleInstanceIpc();
    }

    private void ReleaseSingleInstanceIpc()
    {
        CancellationTokenSource? cts;
        Task? listenerTask;
        EventWaitHandle? wakeEvent;
        EventWaitHandle? quitEvent;
        Mutex? mutex;
        bool ownsMutex;

        lock (_ipcLock)
        {
            cts = _wakeListenerCts;
            _wakeListenerCts = null;

            listenerTask = _wakeListenerTask;
            _wakeListenerTask = null;

            wakeEvent = _wakeEvent;
            _wakeEvent = null;

            quitEvent = _quitEvent;
            _quitEvent = null;

            mutex = _singleInstanceMutex;
            _singleInstanceMutex = null;

            ownsMutex = _ownsSingleInstanceMutex;
            _ownsSingleInstanceMutex = false;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (listenerTask != null)
        {
            try { listenerTask.Wait(1000); } catch { }
        }

        try { wakeEvent?.Dispose(); } catch { }
        try { quitEvent?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }

        if (mutex != null)
        {
            if (ownsMutex)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
            try { mutex.Dispose(); } catch { }
        }
    }

    private static MutexSecurity BuildMutexSecurity()
    {
        var security = new MutexSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User != null)
        {
            security.AddAccessRule(new MutexAccessRule(
                identity.User,
                MutexRights.FullControl,
                AccessControlType.Allow));
        }

        var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        security.AddAccessRule(new MutexAccessRule(
            interactiveSid,
            MutexRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private static EventWaitHandleSecurity BuildEventSecurity()
    {
        var security = new EventWaitHandleSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User != null)
        {
            security.AddAccessRule(new EventWaitHandleAccessRule(
                identity.User,
                EventWaitHandleRights.FullControl,
                AccessControlType.Allow));
        }

        var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        security.AddAccessRule(new EventWaitHandleAccessRule(
            interactiveSid,
            EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
            AccessControlType.Allow));
        return security;
    }

    private static void TrySetMediumIntegrityLabel(SafeHandle handle)
    {
        if (handle.IsInvalid || handle.IsClosed) return;
        IntPtr sd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    MediumIntegritySddl, SDDL_REVISION_1, out sd, out _))
                return;

            if (!GetSecurityDescriptorSacl(sd, out bool saclPresent, out IntPtr sacl, out _) ||
                !saclPresent || sacl == IntPtr.Zero)
                return;

            _ = SetSecurityInfo(
                handle,
                SE_KERNEL_OBJECT,
                LABEL_SECURITY_INFORMATION,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                sacl);
        }
        catch
        {
            // Best-effort MIC lowering; non-elevated processes already run at Medium IL
        }
        finally
        {
            if (sd != IntPtr.Zero)
                LocalFree(sd);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclPresent,
        out IntPtr pSacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(
        SafeHandle handle,
        int objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint pt);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int idx);

    private static void SaveHwndScreenshot(Window win, string path)
    {
        var hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r))
            throw new InvalidOperationException("无法获取截图目标窗口矩形。");

        int w = Math.Max(10, r.Right - r.Left);
        int h = Math.Max(10, r.Bottom - r.Top);
        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.CopyFromScreen(r.Left, r.Top, 0, 0, new System.Drawing.Size(w, h));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private async Task CaptureCapsuleShowcaseAndExitAsync(ConfigAndHistoryStore store, string outPng)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int exitCode = 0;
        var previewWins = new List<Window>(7);
        try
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
            previewWins.Add(bgWall);
            bgWall.Show();

            // 1. Day Mode — Stage 3: Expanded Dual-Chamber Glossy Capsule (228×56)
            ThemeManager.ApplyTheme(false);
            var capDayExpanded = new Views.FloatingSpeedWindow(store, () => { }, () => { })
            {
                Left = 95,
                Top = 65,
                Topmost = true,
            };
            previewWins.Add(capDayExpanded);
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
            previewWins.Add(capDayCollapsed);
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
            previewWins.Add(capDayMicro);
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
            previewWins.Add(capNightExpanded);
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
            previewWins.Add(capNightCollapsed);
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
            previewWins.Add(capNightMicro);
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
                try
                {
                    SaveHwndScreenshot(bgWall, outPng);
                }
                catch
                {
                    exitCode = 1;
                }
            });
        }
        catch
        {
            exitCode = 1;
        }
        finally
        {
            void CleanupAndShutdown()
            {
                for (int i = previewWins.Count - 1; i >= 0; i--)
                {
                    var w = previewWins[i];
                    try
                    {
                        if (w is Views.FloatingSpeedWindow fw)
                            fw.CloseForShutdown();
                        else
                            w.Close();
                    }
                    catch { }
                }
                try { store.FlushHistoryIfDirty(); } catch { }
                try { Shutdown(exitCode); } catch { }
            }

            if (Dispatcher.CheckAccess())
            {
                CleanupAndShutdown();
            }
            else
            {
                try { await Dispatcher.InvokeAsync(CleanupAndShutdown); }
                catch { }
            }
        }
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

    private async Task CaptureWindowAndExitAsync(MainWindow win, ConfigAndHistoryStore store, string outPng)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int exitCode = 0;
        Window? bgWall = null;
        try
        {
            // Place a vivid dark indigo-blue backdrop behind MainWindow to simulate dark/colorful wallpaper
            var bgBrush = new LinearGradientBrush(
                Color.FromRgb(15, 23, 62),
                Color.FromRgb(120, 30, 90),
                35.0);
            bgWall = new Window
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

            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = 110;
            win.Top = 85;
            win.Topmost = true;
            win.Show();
            win.Activate();

            await Task.Delay(700);
            await Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var h = new WindowInteropHelper(win).Handle;
                    GetWindowRect(h, out var wr);
                    GetClientRect(h, out var cr);
                    var pt = new NativePoint();
                    ClientToScreen(h, ref pt);
                    int st = GetWindowLong(h, -16);
                    double rootW = win.Content is FrameworkElement fe ? fe.ActualWidth : 0;
                    double rootH = win.Content is FrameworkElement fe2 ? fe2.ActualHeight : 0;
                    File.WriteAllText(outPng + ".diag.txt",
                        $"STYLE=0x{st:X8}\nWinSize={wr.Right - wr.Left}x{wr.Bottom - wr.Top}\nClientSize={cr.Right - cr.Left}x{cr.Bottom - cr.Top}\nOffset=({pt.X - wr.Left},{pt.Y - wr.Top})\nWPF_Actual={win.ActualWidth}x{win.ActualHeight}\nRootBorder_Actual={rootW}x{rootH}");
                    SaveHwndScreenshot(win, outPng);
                }
                catch
                {
                    exitCode = 1;
                }
            });
        }
        catch
        {
            exitCode = 1;
        }
        finally
        {
            void CleanupAndShutdown()
            {
                try { bgWall?.Close(); } catch { }
                try { win.CleanupForExit(); } catch { }
                try { _engine?.Dispose(); } catch { }
                try { store.FlushHistoryIfDirty(); } catch { }
                try { _metaCache?.Dispose(); } catch { }
                try { Shutdown(exitCode); } catch { }
            }

            if (Dispatcher.CheckAccess())
            {
                CleanupAndShutdown();
            }
            else
            {
                try { await Dispatcher.InvokeAsync(CleanupAndShutdown); }
                catch { }
            }
        }
    }

    private static bool TryRelaunchAsAdministrator(string[] args)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            var forwarded = new List<string>(args.Length + 1);
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--wait-pid", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out _))
                    {
                        i++; // Skip stale PID value
                    }
                    continue;
                }
                if (string.Equals(args[i], "--no-elevate", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                forwarded.Add(args[i]);
            }
            forwarded.Add("--no-elevate");

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = string.Join(" ", forwarded.Select(QuoteWindowsArgument)),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            using var proc = Process.Start(psi);
            return proc != null;
        }
        catch
        {
            return false;
        }
    }

    private static string QuoteWindowsArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        bool needsQuotes = false;
        foreach (char c in arg)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
            return arg;

        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static int RunCliSelfTest()
    {
        try
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "TrafficMonitor_SelfTest_" + Guid.NewGuid().ToString("N"));
            ProcessMetadataCache? cache = null;
            try
            {
                var store = new ConfigAndHistoryStore(tmpDir);
                cache = new ProcessMetadataCache();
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
                try { cache?.Dispose(); } catch { }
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
        try { _mainWindow?.CleanupForExit(); } catch { }
        try { _engine?.Dispose(); } catch { }
        try { _store?.FlushHistoryIfDirty(); } catch { }
        try { _metaCache?.Dispose(); } catch { }

        ReleaseSingleInstanceIpc();

        base.OnExit(e);
    }
}
