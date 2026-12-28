using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;

namespace NetFlowGlass.Views;

public enum FloatingDockSide : int
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 3,
}

public enum FloatingCapsuleStage : int
{
    /// <summary>Stage 1 (Tri-Fold Resting Edge State): 10×86 vertical / 92×10 top micro-gauge ticks.</summary>
    MicroGauge = 0,
    /// <summary>Stage 2 (Tri-Fold Hover / Classic Resting State): 46×98 vertical / 148×36 top digital capsule.</summary>
    CompactDigital = 1,
    /// <summary>Stage 3 (Dragging / Free-Floating / Classic Hover): 228×56 large dual-chamber horizontal capsule.</summary>
    ExpandedLarge = 2,
}

public partial class FloatingSpeedWindow : Window
{
    private const double CanvasWidth = 252.0;
    private const double CanvasHeight = 120.0;

    // Stage 3: Large Dual-Chamber Horizontal Capsule (Live Speed + Today Cumulative)
    private const double ExpandedCapsuleWidth = 228.0;
    private const double ExpandedCapsuleHeight = 56.0;

    // Stage 2: Upright Vertical Digital Capsule (Left/Right Edge) & Mini Top Digital Capsule
    private const double CollapsedSideWidth = 46.0;
    private const double CollapsedSideHeight = 98.0;
    private const double CollapsedTopWidth = 148.0;
    private const double CollapsedTopHeight = 36.0;

    // Stage 1: Tri-Fold Ultra-Slim Micro-Gauge Capsule (barely ~11px edge footprint, clears webpage scrollbar!)
    private const double MicroSideWidth = 10.0;
    private const double MicroSideHeight = 86.0;
    private const double MicroTopWidth = 92.0;
    private const double MicroTopHeight = 10.0;

    private const double EdgeGapDip = 1.5;
    private const double SnapThresholdDip = 26.0;
    private const double DragStartThresholdDip = 3.5;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public WIN32_RECT rcMonitor;
        public WIN32_RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out WIN32_RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out WIN32_POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(WIN32_POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(
        IntPtr hmonitor,
        int dpiType,
        out uint dpiX,
        out uint dpiY);

    private static readonly Duration StandardMorphDuration = new(TimeSpan.FromMilliseconds(240));
    private static readonly Duration SpringDragMorphDuration = new(TimeSpan.FromMilliseconds(285));
    private static readonly Duration LiftDuration = new(TimeSpan.FromMilliseconds(170));
    private static readonly Duration MagneticSnapDuration = new(TimeSpan.FromMilliseconds(185));

    private readonly ConfigAndHistoryStore _store;
    private readonly Action _showMainCallback;
    private readonly Action _toggleThemeCallback;
    private readonly DispatcherTimer _hoverExpandTimer;
    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _opacitySaveTimer;

    private readonly Border[] _sideUpTicks;
    private readonly Border[] _sideDownTicks;
    private readonly Border[] _topUpTicks;
    private readonly Border[] _topDownTicks;

    private FloatingDockSide _dockSide;
    private FloatingCapsuleStage _currentStage = FloatingCapsuleStage.ExpandedLarge;
    private bool _triFoldMode = true;
    private bool _pinExpanded;
    private bool _isSyncingSlider;
    private bool _isSyncingModeMenu;
    private double _shellOpacity = 0.88;
    private bool _opacityDirty;
    private bool _isDarkTheme = true;
    private bool _allowShutdownClose;
    private bool _isClosed;
    private bool _displayEventsSubscribed;
    private bool _isConstructing = true;
    private bool _sourceInitialized;
    private bool _explicitManualPositionBeforeShow;
    private bool _restoredSavedPosition;
    private double _restoredSavedLeft;
    private double _restoredSavedTop;
    private (int PhysX, int PhysY)? _pendingPhysicalRestore;
    private int _snapAnimationGeneration;

    // Cached live metrics for hidden zero-overhead & instant stage-switch refresh
    private long _cachedDownBps;
    private long _cachedUpBps;
    private long _cachedTodayDownBytes;
    private long _cachedTodayUpBytes;
    private bool _hasCachedMetrics;

    // Non-blocking 60/120fps cursor-anchored drag state
    private bool _isPointerDown;
    private bool _isDraggingActive;
    private FloatingDockSide _dragOriginDockSide;
    private double _dragStartCursorDipX;
    private double _dragStartCursorDipY;
    private double _lastCursorDipX;
    private double _lastCursorDipY;
    private double _dragStartWidth;
    private double _dragStartHeight;
    private double _startGrabRatioX = 0.5;
    private double _startGrabRatioY = 0.5;

    public FloatingSpeedWindow(ConfigAndHistoryStore store, Action showMainCallback, Action toggleThemeCallback)
    {
        InitializeComponent();
        _store = store;
        _showMainCallback = showMainCallback;
        _toggleThemeCallback = toggleThemeCallback;

        _sideUpTicks = new[] { SideUpTick0, SideUpTick1, SideUpTick2, SideUpTick3, SideUpTick4 };
        _sideDownTicks = new[] { SideDownTick0, SideDownTick1, SideDownTick2, SideDownTick3, SideDownTick4 };
        _topUpTicks = new[] { TopUpTick0, TopUpTick1, TopUpTick2, TopUpTick3, TopUpTick4 };
        _topDownTicks = new[] { TopDownTick0, TopDownTick1, TopDownTick2, TopDownTick3, TopDownTick4 };

        // 120ms hover-intent debounce prevents accidental pops when sweeping mouse to browser scrollbar
        _hoverExpandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hoverExpandTimer.Tick += (_, _) =>
        {
            _hoverExpandTimer.Stop();
            if (_isClosed || !IsVisible || _isDraggingActive || _isPointerDown || !CapsuleRoot.IsMouseOver)
                return;
            if (_dockSide == FloatingDockSide.None || _pinExpanded)
                return;

            var targetHoverStage = _triFoldMode
                ? FloatingCapsuleStage.CompactDigital
                : FloatingCapsuleStage.ExpandedLarge;

            if (_currentStage != targetHoverStage)
            {
                SetCapsuleStage(targetHoverStage, animate: true, useSpring: false);
            }
        };

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!_isClosed &&
                IsVisible &&
                !_isDraggingActive &&
                !_isPointerDown &&
                !CapsuleRoot.IsMouseOver &&
                !(CapsuleContextMenu?.IsOpen ?? false) &&
                _dockSide != FloatingDockSide.None &&
                !_pinExpanded)
            {
                SetCapsuleStage(GetRestingStageForCurrentMode(), animate: true, useSpring: false);
            }
        };

        _opacitySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        _opacitySaveTimer.Tick += (_, _) =>
        {
            _opacitySaveTimer.Stop();
            FlushOpacitySettingIfDirty();
        };

        var s = _store.GetSettings();
        _dockSide = (FloatingDockSide)Math.Clamp(s.FloatingDockEdge, 0, 3);
        _triFoldMode = s.FloatingTriFoldMode;
        _pinExpanded = s.FloatingPinExpanded;
        _shellOpacity = double.IsFinite(s.FloatingOpacity) ? Math.Clamp(s.FloatingOpacity, 0.15, 1.0) : 0.86;

        SyncFoldModeMenuChecks();
        SyncOpacityControls(_shellOpacity);
        ApplyCapsuleTheme(ThemeManager.CurrentIsDark);
        UpdateCapsuleGeometry(CapsuleRoot.Width, CapsuleRoot.Height);

        WindowStartupLocation = WindowStartupLocation.Manual;
        bool hasCandidatePosition = s.HasSavedFloatingPosition &&
                                    double.IsFinite(s.FloatingLeft) &&
                                    double.IsFinite(s.FloatingTop) &&
                                    !(s.FloatingLeft == -1 && s.FloatingTop == -1);
        if (hasCandidatePosition)
        {
            if (s.FloatingPositionIsPhysicalPx)
            {
                if (Math.Abs(s.FloatingLeft) <= 1_000_000 && Math.Abs(s.FloatingTop) <= 1_000_000)
                {
                    int physX = (int)Math.Round(s.FloatingLeft);
                    int physY = (int)Math.Round(s.FloatingTop);
                    if (IsPhysicalPositionVisibleOnAnyMonitor(physX, physY))
                    {
                        _pendingPhysicalRestore = (physX, physY);
                    }
                    else
                    {
                        RecoverToPrimaryBottomRight();
                    }
                }
                else
                {
                    RecoverToPrimaryBottomRight();
                }
            }
            else if (IsPositionVisibleOnAnyMonitor(s.FloatingLeft, s.FloatingTop))
            {
                Left = s.FloatingLeft;
                Top = s.FloatingTop;
                _restoredSavedPosition = true;
                _restoredSavedLeft = s.FloatingLeft;
                _restoredSavedTop = s.FloatingTop;
            }
            else
            {
                RecoverToPrimaryBottomRight();
            }
        }
        else
        {
            RecoverToPrimaryBottomRight();
        }

        Loaded += (_, _) =>
        {
            if (_isClosed) return;
            EnsureToolWindowStealthApplied();
            ApplyPendingPhysicalRestore();
            if (!_displayEventsSubscribed)
            {
                _displayEventsSubscribed = true;
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            }

            // Re-verify legacy DIP saved startup position with true per-monitor HwndSource DPI transform
            if (_restoredSavedPosition &&
                Math.Abs(Left - _restoredSavedLeft) < 0.5 &&
                Math.Abs(Top - _restoredSavedTop) < 0.5 &&
                !IsPositionVisibleOnAnyMonitor(Left, Top))
            {
                RecoverToPrimaryBottomRight();
            }

            ApplyDockAlignmentLayout();
            SetCapsuleStage(
                GetRestingStageForCurrentMode(),
                animate: false,
                useSpring: false,
                realignWindow: !_explicitManualPositionBeforeShow);
            if (!_explicitManualPositionBeforeShow)
            {
                AlignWindowToDockedEdge();
            }
            if (_hasCachedMetrics)
            {
                ApplyMetricsToActiveStage();
            }
        };

        IsVisibleChanged += (_, _) =>
        {
            if (_isClosed) return;
            if (IsVisible)
            {
                EnsureToolWindowStealthApplied();
                if (_hasCachedMetrics)
                {
                    ApplyMetricsToActiveStage();
                }
            }
            else
            {
                SuspendActiveInteractionsAndTimers();
            }
        };

        _isConstructing = false;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (!_isConstructing &&
            !_sourceInitialized &&
            Visibility != Visibility.Visible &&
            (e.Property == LeftProperty || e.Property == TopProperty) &&
            e.NewValue is double d &&
            double.IsFinite(d) &&
            new WindowInteropHelper(this).Handle == IntPtr.Zero)
        {
            _explicitManualPositionBeforeShow = true;
            _pendingPhysicalRestore = null;
            _restoredSavedPosition = false;
        }
    }

    public void CloseForShutdown()
    {
        _allowShutdownClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowShutdownClose)
        {
            e.Cancel = true;
            Hide();
            _store.UpdateSettings(s => s.ShowFloatingWidget = false);
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        SuspendActiveInteractionsAndTimers();
        if (_displayEventsSubscribed)
        {
            _displayEventsSubscribed = false;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        }
        base.OnClosed(e);
    }

    private void SuspendActiveInteractionsAndTimers()
    {
        ClearWindowPositionAnimations();
        _hoverExpandTimer.Stop();
        _collapseTimer.Stop();
        _opacitySaveTimer.Stop();
        CancelPointerDragState();
        FlushOpacitySettingIfDirty();
    }

    private static (double ScaleX, double ScaleY) GetMonitorScaleForPoint(int physX, int physY)
    {
        try
        {
            IntPtr hMon = MonitorFromPoint(new WIN32_POINT { X = physX, Y = physY }, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero &&
                GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 &&
                dpiX > 0 &&
                dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch
        {
            // Fall back to 96 DPI (1.0x) if shcore.dll is unavailable
        }
        return (1.0, 1.0);
    }

    private static System.Drawing.Rectangle GetPrimaryWorkingAreaPhysical()
    {
        try
        {
            var primary = System.Windows.Forms.Screen.PrimaryScreen;
            if (primary != null && !primary.WorkingArea.IsEmpty)
                return primary.WorkingArea;
        }
        catch
        {
            // Fall back to Win32 primary monitor query below
        }

        try
        {
            IntPtr hPrimary = MonitorFromPoint(new WIN32_POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTONEAREST);
            if (hPrimary != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hPrimary, ref mi))
                {
                    return System.Drawing.Rectangle.FromLTRB(
                        mi.rcWork.Left,
                        mi.rcWork.Top,
                        mi.rcWork.Right,
                        mi.rcWork.Bottom);
                }
            }
        }
        catch
        {
            // Fall through to SystemParameters.WorkArea fallback
        }

        return System.Drawing.Rectangle.Empty;
    }

    private void RecoverToPrimaryBottomRight()
    {
        ClearWindowPositionAnimations();
        _dockSide = FloatingDockSide.None;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var wa = GetPrimaryWorkingAreaPhysical();
            if (!wa.IsEmpty && wa.Width > 0 && wa.Height > 0)
            {
                var (primScaleX, primScaleY) = GetMonitorScaleForPoint(
                    wa.Left + wa.Width / 2,
                    wa.Top + wa.Height / 2);
                int targetW = Math.Max(1, (int)Math.Round(CanvasWidth * primScaleX));
                int targetH = Math.Max(1, (int)Math.Round(CanvasHeight * primScaleY));
                int marginX = (int)Math.Round(12 * primScaleX);
                int marginY = (int)Math.Round(18 * primScaleY);
                int physX = Math.Max(wa.Left, wa.Right - targetW - marginX);
                int physY = Math.Max(wa.Top, wa.Bottom - targetH - marginY);

                SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    physX,
                    physY,
                    targetW,
                    targetH,
                    SWP_NOZORDER | SWP_NOACTIVATE);

                // If crossing from a higher-DPI disconnected monitor triggered WM_DPICHANGED and nudged rect, lock exact primary target.
                if (GetWindowRect(hwnd, out var afterRc) &&
                    (afterRc.Left != physX ||
                     afterRc.Top != physY ||
                     (afterRc.Right - afterRc.Left) != targetW ||
                     (afterRc.Bottom - afterRc.Top) != targetH))
                {
                    SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        physX,
                        physY,
                        targetW,
                        targetH,
                        SWP_NOZORDER | SWP_NOACTIVATE);
                }
                return;
            }
        }

        var primary = SystemParameters.WorkArea;
        Left = primary.Right - CanvasWidth - 12;
        Top = primary.Bottom - CanvasHeight - 18;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        Dispatcher.BeginInvoke(HandleDisplaySettingsChangedOnUi);
    }

    private void HandleDisplaySettingsChangedOnUi()
    {
        if (_isClosed || _isDraggingActive) return;

        bool visible;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rc))
        {
            visible = IsPhysicalRectVisibleOnAnyMonitor(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
        }
        else
        {
            visible = IsPositionVisibleOnAnyMonitor(Left, Top);
        }

        if (!visible)
        {
            RecoverToPrimaryBottomRight();
            ApplyDockAlignmentLayout();
            SetCapsuleStage(GetRestingStageForCurrentMode(), animate: false, useSpring: false);
            return;
        }

        if (_dockSide != FloatingDockSide.None)
        {
            AlignWindowToDockedEdge(animateSnap: false);
        }
        else
        {
            ClampFreeFloatingInsideMonitor(GetCurrentMonitorBoundsDip());
        }
    }

    private void ClampFreeFloatingInsideMonitor(Rect area)
    {
        ClearWindowPositionAnimations();
        var (freeOffX, freeOffY) = GetCapsuleOffsetInsideWindow(FloatingDockSide.None, ExpandedCapsuleWidth, ExpandedCapsuleHeight);
        double pillLeft = Left + freeOffX;
        double pillTop = Top + freeOffY;
        double clampedLeft = Math.Clamp(pillLeft, area.Left + 2.0, Math.Max(area.Left + 2.0, area.Right - ExpandedCapsuleWidth - 2.0));
        double clampedTop = Math.Clamp(pillTop, area.Top + 2.0, Math.Max(area.Top + 2.0, area.Bottom - ExpandedCapsuleHeight - 2.0));
        Left = clampedLeft - freeOffX;
        Top = clampedTop - freeOffY;
    }

    private Rect ConvertPhysicalRectToDip(int left, int top, int right, int bottom)
    {
        var target = HwndSource.FromVisual(this)?.CompositionTarget;
        if (target != null)
        {
            Matrix m = target.TransformFromDevice;
            Point tl = m.Transform(new Point(left, top));
            Point br = m.Transform(new Point(right, bottom));
            return new Rect(tl, br);
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        return new Rect(
            left / scaleX,
            top / scaleY,
            Math.Max(0, right - left) / scaleX,
            Math.Max(0, bottom - top) / scaleY);
    }

    private bool IsPositionVisibleOnAnyMonitor(double leftDip, double topDip)
    {
        if (!double.IsFinite(leftDip) || !double.IsFinite(topDip))
            return false;

        var windowRectDip = new Rect(leftDip, topDip, CanvasWidth, CanvasHeight);
        try
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                var wa = screen.WorkingArea;
                var workDip = ConvertPhysicalRectToDip(wa.Left, wa.Top, wa.Right, wa.Bottom);
                var intersect = Rect.Intersect(windowRectDip, workDip);
                if (!intersect.IsEmpty && intersect.Width >= 24.0 && intersect.Height >= 24.0)
                    return true;
            }
            return false;
        }
        catch
        {
            var intersect = Rect.Intersect(windowRectDip, SystemParameters.WorkArea);
            return !intersect.IsEmpty && intersect.Width >= 24.0 && intersect.Height >= 24.0;
        }
    }

    private static bool IsPhysicalRectVisibleOnAnyMonitor(int physLeft, int physTop, int physWidth, int physHeight)
    {
        var winRect = new System.Drawing.Rectangle(physLeft, physTop, Math.Max(1, physWidth), Math.Max(1, physHeight));
        try
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                var intersect = System.Drawing.Rectangle.Intersect(winRect, screen.WorkingArea);
                if (!intersect.IsEmpty && intersect.Width >= 24 && intersect.Height >= 24)
                    return true;
            }
            return false;
        }
        catch
        {
            var wa = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? default;
            if (wa.IsEmpty) return false;
            var intersect = System.Drawing.Rectangle.Intersect(winRect, wa);
            return !intersect.IsEmpty && intersect.Width >= 24 && intersect.Height >= 24;
        }
    }

    private static bool IsPhysicalPositionVisibleOnAnyMonitor(int physX, int physY)
        => IsPhysicalRectVisibleOnAnyMonitor(physX, physY, (int)CanvasWidth, (int)CanvasHeight);

    private void ApplyPendingPhysicalRestore()
    {
        if (_explicitManualPositionBeforeShow || !_pendingPhysicalRestore.HasValue)
        {
            _pendingPhysicalRestore = null;
            return;
        }

        var (physX, physY) = _pendingPhysicalRestore.Value;
        _pendingPhysicalRestore = null;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var (targetScaleX, targetScaleY) = GetMonitorScaleForPoint(
            physX + (int)(CanvasWidth / 2),
            physY + (int)(CanvasHeight / 2));
        int targetW = Math.Max(1, (int)Math.Round(CanvasWidth * targetScaleX));
        int targetH = Math.Max(1, (int)Math.Round(CanvasHeight * targetScaleY));

        SetWindowPos(
            hwnd,
            IntPtr.Zero,
            physX,
            physY,
            targetW,
            targetH,
            SWP_NOZORDER | SWP_NOACTIVATE);

        // If crossing mixed-DPI monitors triggered WM_DPICHANGED and altered origin or size, lock exact target physical rect.
        if (GetWindowRect(hwnd, out var afterRc) &&
            (afterRc.Left != physX ||
             afterRc.Top != physY ||
             (afterRc.Right - afterRc.Left) != targetW ||
             (afterRc.Bottom - afterRc.Top) != targetH))
        {
            SetWindowPos(
                hwnd,
                IntPtr.Zero,
                physX,
                physY,
                targetW,
                targetH,
                SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    private (int PhysX, int PhysY) CapturePhysicalPositionForSave(double targetLeftDip, double targetTopDip)
    {
        double curLeftDip = Left;
        double curTopDip = Top;
        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var target = HwndSource.FromVisual(this)?.CompositionTarget;
        if (target != null)
        {
            Matrix toDevice = target.TransformToDevice;
            if (toDevice.M11 > 0 && double.IsFinite(toDevice.M11)) scaleX = toDevice.M11;
            if (toDevice.M22 > 0 && double.IsFinite(toDevice.M22)) scaleY = toDevice.M22;
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rc))
        {
            double deltaX = double.IsFinite(targetLeftDip) && double.IsFinite(curLeftDip)
                ? (targetLeftDip - curLeftDip) * scaleX
                : 0.0;
            double deltaY = double.IsFinite(targetTopDip) && double.IsFinite(curTopDip)
                ? (targetTopDip - curTopDip) * scaleY
                : 0.0;
            return (rc.Left + (int)Math.Round(deltaX), rc.Top + (int)Math.Round(deltaY));
        }

        return ((int)Math.Round(targetLeftDip * scaleX), (int)Math.Round(targetTopDip * scaleY));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _sourceInitialized = true;
        EnsureToolWindowStealthApplied();
        ApplyPendingPhysicalRestore();
    }

    private void EnsureToolWindowStealthApplied()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            DwmBackdropHelper.ApplyToolWindowStealth(hwnd);
        }
    }

    private FloatingCapsuleStage GetRestingStageForCurrentMode()
    {
        if (_dockSide == FloatingDockSide.None || _pinExpanded)
            return FloatingCapsuleStage.ExpandedLarge;

        return _triFoldMode
            ? FloatingCapsuleStage.MicroGauge
            : FloatingCapsuleStage.CompactDigital;
    }

    private void SyncFoldModeMenuChecks()
    {
        _isSyncingModeMenu = true;
        try
        {
            if (TriFoldModeMenuItem != null)
                TriFoldModeMenuItem.IsChecked = _triFoldMode;
            if (ClassicFoldModeMenuItem != null)
                ClassicFoldModeMenuItem.IsChecked = !_triFoldMode;
            if (PinExpandedMenuItem != null)
                PinExpandedMenuItem.IsChecked = _pinExpanded;
        }
        finally
        {
            _isSyncingModeMenu = false;
        }
    }

    /// <summary>
    /// Renders authentic 3D two-piece capsule gradients for Horizontal (Stage 3)
    /// and Upright Vertical (Stage 1 Micro-Gauge & Stage 2 Digital) orientations.
    /// </summary>
    public void ApplyCapsuleTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        if (isDark)
        {
            // Horizontal Expanded Night Mode
            LeftCapChamberBorder.Background = CreateVerticalGradient(
                (0.00, "#F62A354B"),
                (0.38, "#F21C2436"),
                (0.82, "#F2141A28"),
                (1.00, "#F60F1420"));

            RightCrystalChamberBorder.Background = CreateVerticalGradient(
                (0.00, "#CC243044"),
                (0.45, "#C2182132"),
                (0.85, "#C4121927"),
                (1.00, "#CE0E1420"));

            CapsuleOverlapRingBorder.Background = CreateVerticalGradient(
                (0.00, "#E02E3B52"),
                (0.45, "#D6202A3E"),
                (1.00, "#DC141B29"));
            CapsuleOverlapRingBorder.BorderBrush = MakeBrush("#22FFFFFF");

            TopSpecularHighlightBorder.Background = CreateVerticalGradient(
                (0.00, "#40FFFFFF"),
                (0.55, "#14FFFFFF"),
                (1.00, "#00FFFFFF"));

            BottomCylinderShadeBorder.Background = CreateVerticalGradient(
                (0.00, "#00000000"),
                (1.00, "#38000000"));

            // Upright Vertical Standing Night Mode (Left-to-right cylindrical shading!)
            VertUpperCapBorder.Background = CreateHorizontalGradient(
                (0.00, "#F62B364C"),
                (0.36, "#F21E2739"),
                (0.80, "#F2151B2A"),
                (1.00, "#F6101521"));

            VertLowerCrystalBorder.Background = CreateHorizontalGradient(
                (0.00, "#CC253145"),
                (0.42, "#C2192233"),
                (0.84, "#C4131A28"),
                (1.00, "#CE0E1420"));

            VertWaistRingBorder.Background = CreateHorizontalGradient(
                (0.00, "#E02F3C54"),
                (0.45, "#D6212B40"),
                (1.00, "#DC151C2B"));
            VertWaistRingBorder.BorderBrush = MakeBrush("#26FFFFFF");

            VertLeftSpecularBorder.Background = CreateHorizontalGradient(
                (0.00, "#3EFFFFFF"),
                (0.55, "#12FFFFFF"),
                (1.00, "#00FFFFFF"));

            VertRightCylinderShadeBorder.Background = CreateHorizontalGradient(
                (0.00, "#00000000"),
                (1.00, "#38000000"));

            // Top Edge Horizontal Mini-Capsule Night Mode
            CollapsedTopUnifiedBorder.Background = CreateVerticalGradient(
                (0.00, "#F62B364D"),
                (0.42, "#F21C2436"),
                (0.85, "#F2131A28"),
                (1.00, "#F60E131E"));
            TopMiniSpecularBorder.Background = TopSpecularHighlightBorder.Background;

            OuterCapsuleRimBorder.BorderBrush = CreateVerticalGradient(
                (0.00, "#56FFFFFF"),
                (0.50, "#2AFFFFFF"),
                (1.00, "#1E94A3B8"));

            CapsuleDropShadow.Color = Color.FromRgb(0, 0, 0);
            CapsuleDropShadow.Opacity = 0.36;
        }
        else
        {
            // Horizontal Expanded Day Mode (Pearl-White Cap + Clear Translucent Gelatin Body)
            LeftCapChamberBorder.Background = CreateVerticalGradient(
                (0.00, "#FEFFFFFF"),
                (0.38, "#FAF6FAFF"),
                (0.80, "#F6E8F0FA"),
                (1.00, "#F7DAE5F3"));

            RightCrystalChamberBorder.Background = CreateVerticalGradient(
                (0.00, "#CFEFF7FF"),
                (0.45, "#C2E3F0FB"),
                (0.85, "#C6D7E7F6"),
                (1.00, "#D0E0EDF9"));

            CapsuleOverlapRingBorder.Background = CreateVerticalGradient(
                (0.00, "#F4FFFFFF"),
                (0.45, "#E8EEF5FC"),
                (1.00, "#EAD8E4F2"));
            CapsuleOverlapRingBorder.BorderBrush = MakeBrush("#3D94A3B8");

            TopSpecularHighlightBorder.Background = CreateVerticalGradient(
                (0.00, "#B8FFFFFF"),
                (0.60, "#42FFFFFF"),
                (1.00, "#00FFFFFF"));

            BottomCylinderShadeBorder.Background = CreateVerticalGradient(
                (0.00, "#0064748B"),
                (1.00, "#1E475569"));

            // Upright Vertical Standing Day Mode (Upper Pearl Cap + Lower Clear Crystal Body)
            VertUpperCapBorder.Background = CreateHorizontalGradient(
                (0.00, "#FEFFFFFF"),
                (0.36, "#FAF6FAFF"),
                (0.80, "#F5E7EFF9"),
                (1.00, "#F6D9E4F2"));

            VertLowerCrystalBorder.Background = CreateHorizontalGradient(
                (0.00, "#D2F0F8FF"),
                (0.44, "#C4E4F1FB"),
                (0.84, "#C7D8E8F6"),
                (1.00, "#D0DFECF8"));

            VertWaistRingBorder.Background = CreateHorizontalGradient(
                (0.00, "#F4FFFFFF"),
                (0.45, "#E8EEF5FC"),
                (1.00, "#EAD8E4F2"));
            VertWaistRingBorder.BorderBrush = MakeBrush("#3D94A3B8");

            VertLeftSpecularBorder.Background = CreateHorizontalGradient(
                (0.00, "#B4FFFFFF"),
                (0.60, "#3EFFFFFF"),
                (1.00, "#00FFFFFF"));

            VertRightCylinderShadeBorder.Background = CreateHorizontalGradient(
                (0.00, "#0064748B"),
                (1.00, "#1C475569"));

            // Top Edge Horizontal Mini-Capsule Day Mode
            CollapsedTopUnifiedBorder.Background = CreateVerticalGradient(
                (0.00, "#FCFFFFFF"),
                (0.42, "#F7F3F8FD"),
                (0.84, "#F4E5EEF8"),
                (1.00, "#F6D8E3F1"));
            TopMiniSpecularBorder.Background = TopSpecularHighlightBorder.Background;

            OuterCapsuleRimBorder.BorderBrush = CreateVerticalGradient(
                (0.00, "#CCFFFFFF"),
                (0.50, "#7094A3B8"),
                (1.00, "#8864748B"));

            CapsuleDropShadow.Color = Color.FromRgb(15, 23, 42);
            CapsuleDropShadow.Opacity = 0.22;
        }

        if (_hasCachedMetrics && IsVisible && !_isClosed)
        {
            ApplyMetricsToActiveStage();
        }
    }

    public void SetCapsuleOpacity(double opacity, bool persist = true)
    {
        _shellOpacity = Math.Clamp(opacity, 0.15, 1.0);
        ShellVisualLayer.Opacity = _shellOpacity;
        SyncOpacityControls(_shellOpacity);

        if (persist)
        {
            _opacityDirty = true;
            _opacitySaveTimer.Stop();
            _opacitySaveTimer.Start();
        }
    }

    private void SyncOpacityControls(double opacity)
    {
        int pct = (int)Math.Round(opacity * 100.0);
        if (OpacityValueText != null)
            OpacityValueText.Text = $"{pct}%";

        if (OpacitySlider != null && Math.Abs(OpacitySlider.Value - pct) >= 0.5)
        {
            _isSyncingSlider = true;
            try
            {
                OpacitySlider.Value = pct;
            }
            finally
            {
                _isSyncingSlider = false;
            }
        }
        ShellVisualLayer.Opacity = opacity;
    }

    private void FlushOpacitySettingIfDirty()
    {
        if (!_opacityDirty) return;
        _opacityDirty = false;
        double saved = _shellOpacity;
        _store.UpdateSettings(s => s.FloatingOpacity = saved);
    }

    public void UpdateMetrics(long downBps, long upBps, long todayDownBytes, long todayUpBytes)
    {
        _cachedDownBps = downBps;
        _cachedUpBps = upBps;
        _cachedTodayDownBytes = todayDownBytes;
        _cachedTodayUpBytes = todayUpBytes;
        _hasCachedMetrics = true;

        if (!IsVisible || _isClosed) return;

        ApplyMetricsToActiveStage();
    }

    private void ApplyMetricsToActiveStage()
    {
        switch (_currentStage)
        {
            case FloatingCapsuleStage.ExpandedLarge:
                LiveUpText.Text = FormatUtils.FormatWidgetSpeed(_cachedUpBps);
                LiveDownText.Text = FormatUtils.FormatWidgetSpeed(_cachedDownBps);
                TodayUpText.Text = FormatUtils.FormatWidgetTotalBytes(_cachedTodayUpBytes);
                TodayDownText.Text = FormatUtils.FormatWidgetTotalBytes(_cachedTodayDownBytes);
                break;

            case FloatingCapsuleStage.CompactDigital:
            {
                string compactUp = FormatUtils.FormatCompactDockSpeed(_cachedUpBps);
                string compactDown = FormatUtils.FormatCompactDockSpeed(_cachedDownBps);
                if (_dockSide == FloatingDockSide.Top)
                {
                    DockTopUpText.Text = compactUp;
                    DockTopDownText.Text = compactDown;
                }
                else
                {
                    DockSideUpText.Text = compactUp;
                    DockSideDownText.Text = compactDown;
                }
                break;
            }

            case FloatingCapsuleStage.MicroGauge:
            {
                double unlit = _isDarkTheme ? 0.18 : 0.22;
                Border[] upTicks = _dockSide == FloatingDockSide.Top ? _topUpTicks : _sideUpTicks;
                Border[] downTicks = _dockSide == FloatingDockSide.Top ? _topDownTicks : _sideDownTicks;
                for (int i = 0; i < 5; i++)
                {
                    upTicks[i].Opacity = FormatUtils.ComputeGaugeTickOpacity(_cachedUpBps, i, unlit);
                    downTicks[i].Opacity = FormatUtils.ComputeGaugeTickOpacity(_cachedDownBps, i, unlit);
                }
                break;
            }
        }
    }

    public void ForceVisualModeForPreview(FloatingDockSide side, bool collapsed, double? previewOpacity = null)
    {
        var stage = !collapsed
            ? FloatingCapsuleStage.ExpandedLarge
            : FloatingCapsuleStage.CompactDigital;
        ForceStageForPreview(side, stage, triFoldMode: false, previewOpacity: previewOpacity);
    }

    public void ForceStageForPreview(
        FloatingDockSide side,
        FloatingCapsuleStage stage,
        bool triFoldMode = true,
        double? previewOpacity = null)
    {
        _dockSide = side;
        _triFoldMode = triFoldMode;
        _pinExpanded = false;
        SyncFoldModeMenuChecks();
        if (previewOpacity.HasValue)
        {
            SetCapsuleOpacity(previewOpacity.Value, persist: false);
        }
        ApplyDockAlignmentLayout();
        SetCapsuleStage(stage, animate: false, useSpring: false);
    }

    private void CapsuleRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCapsuleGeometry(e.NewSize.Width, e.NewSize.Height);

        // Keep blooming capsule glued smoothly to the mouse cursor on every animation frame while dragging!
        if (_isDraggingActive)
        {
            SyncWindowToCursorDuringDrag(e.NewSize.Width, e.NewSize.Height);
        }
    }

    private void UpdateCapsuleGeometry(double w, double h)
    {
        if (w <= 2 || h <= 2) return;
        // True 180-degree semicircular capsule ends across Micro-Gauge (10×86, r=5),
        // Upright Digital (46×98, r=23), and Large Horizontal (228×56, r=28)!
        double r = Math.Min(w, h) / 2.0;
        var fullRadius = new CornerRadius(r);

        LeftCapChamberBorder.CornerRadius = new CornerRadius(r, 0, 0, r);
        RightCrystalChamberBorder.CornerRadius = new CornerRadius(0, r, r, 0);

        VertUpperCapBorder.CornerRadius = new CornerRadius(r, r, 0, 0);
        VertLowerCrystalBorder.CornerRadius = new CornerRadius(0, 0, r, r);

        CollapsedTopUnifiedBorder.CornerRadius = fullRadius;
        OuterCapsuleRimBorder.CornerRadius = fullRadius;
        HitSurfaceBorder.CornerRadius = fullRadius;

        var pillClip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        pillClip.Freeze();
        ShellClipGrid.Clip = pillClip;
        ContentClipGrid.Clip = pillClip;
    }

    private void ApplyDockAlignmentLayout()
    {
        switch (_dockSide)
        {
            case FloatingDockSide.Left:
                CapsuleRoot.HorizontalAlignment = HorizontalAlignment.Left;
                CapsuleRoot.VerticalAlignment = VerticalAlignment.Center;
                CapsuleRoot.Margin = new Thickness(EdgeGapDip, 10, 10, 10);
                break;

            case FloatingDockSide.Right:
                CapsuleRoot.HorizontalAlignment = HorizontalAlignment.Right;
                CapsuleRoot.VerticalAlignment = VerticalAlignment.Center;
                CapsuleRoot.Margin = new Thickness(10, 10, EdgeGapDip, 10);
                break;

            case FloatingDockSide.Top:
                CapsuleRoot.HorizontalAlignment = HorizontalAlignment.Center;
                CapsuleRoot.VerticalAlignment = VerticalAlignment.Top;
                CapsuleRoot.Margin = new Thickness(10, EdgeGapDip, 10, 10);
                break;

            default:
                CapsuleRoot.HorizontalAlignment = HorizontalAlignment.Center;
                CapsuleRoot.VerticalAlignment = VerticalAlignment.Center;
                CapsuleRoot.Margin = new Thickness(0);
                break;
        }
    }

    private static (double OffsetX, double OffsetY) GetCapsuleOffsetInsideWindow(FloatingDockSide side, double capW, double capH)
    {
        return side switch
        {
            FloatingDockSide.Left => (EdgeGapDip, (CanvasHeight - capH) / 2.0),
            FloatingDockSide.Right => (CanvasWidth - EdgeGapDip - capW, (CanvasHeight - capH) / 2.0),
            FloatingDockSide.Top => ((CanvasWidth - capW) / 2.0, EdgeGapDip),
            _ => ((CanvasWidth - capW) / 2.0, (CanvasHeight - capH) / 2.0),
        };
    }

    private (double Width, double Height) GetDimensionsForStage(FloatingCapsuleStage stage)
    {
        bool isTop = _dockSide == FloatingDockSide.Top;
        return stage switch
        {
            FloatingCapsuleStage.MicroGauge => isTop
                ? (MicroTopWidth, MicroTopHeight)
                : (MicroSideWidth, MicroSideHeight),
            FloatingCapsuleStage.CompactDigital => isTop
                ? (CollapsedTopWidth, CollapsedTopHeight)
                : (CollapsedSideWidth, CollapsedSideHeight),
            _ => (ExpandedCapsuleWidth, ExpandedCapsuleHeight),
        };
    }

    private void SetCapsuleStage(FloatingCapsuleStage stage, bool animate = true, bool useSpring = false, bool realignWindow = true)
    {
        if (!_isDraggingActive && (_dockSide == FloatingDockSide.None || _pinExpanded))
        {
            stage = FloatingCapsuleStage.ExpandedLarge;
        }

        FloatingCapsuleStage previousStage = _currentStage;
        _currentStage = stage;

        if (_hasCachedMetrics && IsVisible && !_isClosed)
        {
            ApplyMetricsToActiveStage();
        }

        if (!_isDraggingActive)
        {
            ApplyDockAlignmentLayout();
            if (realignWindow)
            {
                AlignWindowToDockedEdge();
            }
        }

        bool isTopDock = !_isDraggingActive && _dockSide == FloatingDockSide.Top;
        var (targetW, targetH) = GetDimensionsForStage(stage);

        bool isExpanded = stage == FloatingCapsuleStage.ExpandedLarge;
        bool isCompactDigital = stage == FloatingCapsuleStage.CompactDigital;
        bool isMicroGauge = stage == FloatingCapsuleStage.MicroGauge;

        double targetHorizShellOpacity = isExpanded ? 1.0 : 0.0;
        double targetVertShellOpacity = (!isExpanded && !isTopDock) ? 1.0 : 0.0;
        double targetTopShellOpacity = (!isExpanded && isTopDock) ? 1.0 : 0.0;

        double targetExpandedOpacity = isExpanded ? 1.0 : 0.0;
        double targetSideDigitalOpacity = (isCompactDigital && !isTopDock) ? 1.0 : 0.0;
        double targetTopDigitalOpacity = (isCompactDigital && isTopDock) ? 1.0 : 0.0;
        double targetSideMicroOpacity = (isMicroGauge && !isTopDock) ? 1.0 : 0.0;
        double targetTopMicroOpacity = (isMicroGauge && isTopDock) ? 1.0 : 0.0;

        double slideTargetX = isExpanded
            ? 0.0
            : (_dockSide == FloatingDockSide.Right ? 14.0 : (_dockSide == FloatingDockSide.Left ? -14.0 : 0.0));

        ExpandedPanel.IsHitTestVisible = isExpanded;
        CollapsedSidePanel.IsHitTestVisible = isCompactDigital && !isTopDock;
        CollapsedTopPanel.IsHitTestVisible = isCompactDigital && isTopDock;
        MicroSideGaugePanel.IsHitTestVisible = isMicroGauge && !isTopDock;
        MicroTopGaugePanel.IsHitTestVisible = isMicroGauge && isTopDock;

        if (!animate || !IsLoaded)
        {
            CapsuleRoot.BeginAnimation(WidthProperty, null);
            CapsuleRoot.BeginAnimation(HeightProperty, null);
            HorizontalShellGroup.BeginAnimation(OpacityProperty, null);
            VerticalShellGroup.BeginAnimation(OpacityProperty, null);
            TopCollapsedShellGroup.BeginAnimation(OpacityProperty, null);
            ExpandedPanel.BeginAnimation(OpacityProperty, null);
            CollapsedSidePanel.BeginAnimation(OpacityProperty, null);
            CollapsedTopPanel.BeginAnimation(OpacityProperty, null);
            MicroSideGaugePanel.BeginAnimation(OpacityProperty, null);
            MicroTopGaugePanel.BeginAnimation(OpacityProperty, null);
            ExpandedSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            LeftChamberSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            RightChamberSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);

            CapsuleRoot.Width = targetW;
            CapsuleRoot.Height = targetH;
            HorizontalShellGroup.Opacity = targetHorizShellOpacity;
            VerticalShellGroup.Opacity = targetVertShellOpacity;
            TopCollapsedShellGroup.Opacity = targetTopShellOpacity;
            ExpandedPanel.Opacity = targetExpandedOpacity;
            CollapsedSidePanel.Opacity = targetSideDigitalOpacity;
            CollapsedTopPanel.Opacity = targetTopDigitalOpacity;
            MicroSideGaugePanel.Opacity = targetSideMicroOpacity;
            MicroTopGaugePanel.Opacity = targetTopMicroOpacity;
            ExpandedSlideTransform.X = slideTargetX;
            LeftChamberSlideTransform.X = 0.0;
            RightChamberSlideTransform.X = 0.0;
            UpdateCapsuleGeometry(targetW, targetH);
            return;
        }

        Duration dur = useSpring ? SpringDragMorphDuration : StandardMorphDuration;
        IEasingFunction sizeEase = useSpring
            ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 }
            : new CubicEase { EasingMode = EasingMode.EaseOut };
        var smoothEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        AnimateDouble(CapsuleRoot, WidthProperty, targetW, dur, sizeEase);
        AnimateDouble(CapsuleRoot, HeightProperty, targetH, dur, sizeEase);
        AnimateDouble(HorizontalShellGroup, OpacityProperty, targetHorizShellOpacity, dur, smoothEase);
        AnimateDouble(VerticalShellGroup, OpacityProperty, targetVertShellOpacity, dur, smoothEase);
        AnimateDouble(TopCollapsedShellGroup, OpacityProperty, targetTopShellOpacity, dur, smoothEase);
        AnimateDouble(ExpandedPanel, OpacityProperty, targetExpandedOpacity, dur, smoothEase);
        AnimateDouble(CollapsedSidePanel, OpacityProperty, targetSideDigitalOpacity, dur, smoothEase);
        AnimateDouble(CollapsedTopPanel, OpacityProperty, targetTopDigitalOpacity, dur, smoothEase);
        AnimateDouble(MicroSideGaugePanel, OpacityProperty, targetSideMicroOpacity, dur, smoothEase);
        AnimateDouble(MicroTopGaugePanel, OpacityProperty, targetTopMicroOpacity, dur, smoothEase);
        AnimateDouble(ExpandedSlideTransform, TranslateTransform.XProperty, slideTargetX, dur, smoothEase);

        // Staggered dual-chamber drawer reveal when blooming into Stage 3 (especially during drag!)
        if (isExpanded && previousStage != FloatingCapsuleStage.ExpandedLarge)
        {
            LeftChamberSlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation
            {
                From = 9.0,
                To = 0.0,
                Duration = dur,
                EasingFunction = smoothEase,
            });
            RightChamberSlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation
            {
                From = -9.0,
                To = 0.0,
                Duration = dur,
                EasingFunction = smoothEase,
            });
        }
        else
        {
            AnimateDouble(LeftChamberSlideTransform, TranslateTransform.XProperty, 0.0, dur, smoothEase);
            AnimateDouble(RightChamberSlideTransform, TranslateTransform.XProperty, 0.0, dur, smoothEase);
        }
    }

    private void AnimateDragLift(bool lifted)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double targetScale = lifted ? 1.045 : 1.0;
        double targetBlur = lifted ? 18.0 : 11.0;
        double targetDepth = lifted ? 5.0 : 2.5;

        AnimateDouble(CapsuleLiftScale, ScaleTransform.ScaleXProperty, targetScale, LiftDuration, ease);
        AnimateDouble(CapsuleLiftScale, ScaleTransform.ScaleYProperty, targetScale, LiftDuration, ease);
        AnimateDouble(CapsuleDropShadow, DropShadowEffect.BlurRadiusProperty, targetBlur, LiftDuration, ease);
        AnimateDouble(CapsuleDropShadow, DropShadowEffect.ShadowDepthProperty, targetDepth, LiftDuration, ease);
    }

    private static void AnimateDouble(IAnimatable target, DependencyProperty prop, double toValue, Duration duration, IEasingFunction ease)
    {
        var anim = new DoubleAnimation
        {
            To = toValue,
            Duration = duration,
            EasingFunction = ease,
        };
        target.BeginAnimation(prop, anim);
    }

    private void ClearWindowPositionAnimations()
    {
        _snapAnimationGeneration++;
        double curL = Left;
        double curT = Top;
        if (double.IsFinite(curL)) Left = curL;
        if (double.IsFinite(curT)) Top = curT;
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
    }

    private Rect GetCurrentMonitorBoundsDip()
    {
        try
        {
            WIN32_POINT pt;
            bool hasPt = false;

            if (_isDraggingActive && GetCursorPos(out pt))
            {
                hasPt = true;
            }
            else
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var wr))
                {
                    pt = new WIN32_POINT
                    {
                        X = (wr.Left + wr.Right) / 2,
                        Y = (wr.Top + wr.Bottom) / 2,
                    };
                    hasPt = true;
                }
                else if (GetCursorPos(out pt))
                {
                    hasPt = true;
                }
            }

            if (hasPt)
            {
                IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(hMon, ref mi))
                    {
                        return ConvertPhysicalRectToDip(
                            mi.rcWork.Left,
                            mi.rcWork.Top,
                            mi.rcWork.Right,
                            mi.rcWork.Bottom);
                    }
                }
            }
        }
        catch
        {
            // Fall back to primary work area below
        }

        return SystemParameters.WorkArea;
    }

    private (double TargetLeft, double TargetTop) ComputeDockedWindowPosition(FloatingDockSide side, Rect area)
    {
        double curLeft = Left;
        double curTop = Top;
        if (!double.IsFinite(curLeft) || !double.IsFinite(curTop))
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var wr))
            {
                var dipRect = ConvertPhysicalRectToDip(wr.Left, wr.Top, wr.Right, wr.Bottom);
                if (!double.IsFinite(curLeft)) curLeft = dipRect.Left;
                if (!double.IsFinite(curTop)) curTop = dipRect.Top;
            }
            if (!double.IsFinite(curLeft)) curLeft = area.Left;
            if (!double.IsFinite(curTop)) curTop = area.Top;
        }

        return side switch
        {
            FloatingDockSide.Left => (
                area.Left,
                Math.Clamp(curTop, area.Top - 8, Math.Max(area.Top - 8, area.Bottom - CanvasHeight + 8))),
            FloatingDockSide.Right => (
                area.Right - CanvasWidth,
                Math.Clamp(curTop, area.Top - 8, Math.Max(area.Top - 8, area.Bottom - CanvasHeight + 8))),
            FloatingDockSide.Top => (
                Math.Clamp(curLeft, area.Left - 8, Math.Max(area.Left - 8, area.Right - CanvasWidth + 8)),
                area.Top),
            _ => (curLeft, curTop),
        };
    }

    private void AlignWindowToDockedEdge(Rect? precomputedArea = null, bool animateSnap = false)
    {
        if (_dockSide == FloatingDockSide.None) return;
        ClearWindowPositionAnimations();

        var area = precomputedArea ?? GetCurrentMonitorBoundsDip();
        var (targetLeft, targetTop) = ComputeDockedWindowPosition(_dockSide, area);

        if (!animateSnap || !IsLoaded || (Math.Abs(Left - targetLeft) < 0.8 && Math.Abs(Top - targetTop) < 0.8))
        {
            Left = targetLeft;
            Top = targetTop;
            return;
        }

        int gen = ++_snapAnimationGeneration;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation
        {
            To = targetLeft,
            Duration = MagneticSnapDuration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
        };
        animX.Completed += (_, _) =>
        {
            if (gen != _snapAnimationGeneration || _isDraggingActive || _isClosed) return;
            Left = targetLeft;
            BeginAnimation(LeftProperty, null);
        };

        var animY = new DoubleAnimation
        {
            To = targetTop,
            Duration = MagneticSnapDuration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
        };
        animY.Completed += (_, _) =>
        {
            if (gen != _snapAnimationGeneration || _isDraggingActive || _isClosed) return;
            Top = targetTop;
            BeginAnimation(TopProperty, null);
        };

        BeginAnimation(LeftProperty, animX);
        BeginAnimation(TopProperty, animY);
    }

    private void CapsuleRoot_MouseEnter(object sender, MouseEventArgs e)
    {
        _collapseTimer.Stop();
        if (_isDraggingActive || _isPointerDown) return;
        if (_dockSide == FloatingDockSide.None || _pinExpanded) return;

        var targetHoverStage = _triFoldMode
            ? FloatingCapsuleStage.CompactDigital
            : FloatingCapsuleStage.ExpandedLarge;

        if (_currentStage == FloatingCapsuleStage.MicroGauge)
        {
            _hoverExpandTimer.Stop();
            _hoverExpandTimer.Start();
        }
        else if (_currentStage != targetHoverStage && !_triFoldMode)
        {
            SetCapsuleStage(targetHoverStage, animate: true, useSpring: false);
        }
    }

    private void CapsuleRoot_MouseLeave(object sender, MouseEventArgs e)
    {
        _hoverExpandTimer.Stop();
        if (_dockSide != FloatingDockSide.None &&
            !_pinExpanded &&
            !_isDraggingActive &&
            !_isPointerDown &&
            !(CapsuleContextMenu?.IsOpen ?? false))
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private void CapsuleRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2)
        {
            CancelPointerDragState();
            _showMainCallback();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed)
        {
            _hoverExpandTimer.Stop();
            _collapseTimer.Stop();
            ClearWindowPositionAnimations();

            Point ptWin = e.GetPosition(this);
            Point ptCap = e.GetPosition(CapsuleRoot);

            _dragStartWidth = Math.Max(10.0, CapsuleRoot.ActualWidth);
            _dragStartHeight = Math.Max(10.0, CapsuleRoot.ActualHeight);
            _startGrabRatioX = Math.Clamp(ptCap.X / _dragStartWidth, 0.08, 0.92);
            _startGrabRatioY = Math.Clamp(ptCap.Y / _dragStartHeight, 0.10, 0.90);

            _dragOriginDockSide = _dockSide;
            _dragStartCursorDipX = Left + ptWin.X;
            _dragStartCursorDipY = Top + ptWin.Y;
            _lastCursorDipX = _dragStartCursorDipX;
            _lastCursorDipY = _dragStartCursorDipY;

            _isPointerDown = true;
            _isDraggingActive = false;
            CapsuleRoot.CaptureMouse();
            e.Handled = true;
        }
    }

    private void CapsuleRoot_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishPointerDrag();
            return;
        }

        Point ptWin = e.GetPosition(this);
        _lastCursorDipX = Left + ptWin.X;
        _lastCursorDipY = Top + ptWin.Y;

        if (!_isDraggingActive)
        {
            double dx = _lastCursorDipX - _dragStartCursorDipX;
            double dy = _lastCursorDipY - _dragStartCursorDipY;
            if (Math.Sqrt(dx * dx + dy * dy) < DragStartThresholdDip)
                return;

            // Begin full-framerate liquid-spring drag bloom into Stage 3 (228×56)!
            _isDraggingActive = true;
            _dockSide = FloatingDockSide.None;
            ApplyDockAlignmentLayout();

            double curW = Math.Max(10.0, CapsuleRoot.ActualWidth);
            double curH = Math.Max(10.0, CapsuleRoot.ActualHeight);
            SyncWindowToCursorDuringDrag(curW, curH);

            AnimateDragLift(lifted: true);
            SetCapsuleStage(FloatingCapsuleStage.ExpandedLarge, animate: true, useSpring: true);
        }
        else
        {
            double curW = Math.Max(10.0, CapsuleRoot.ActualWidth);
            double curH = Math.Max(10.0, CapsuleRoot.ActualHeight);
            SyncWindowToCursorDuringDrag(curW, curH);
        }
    }

    private void SyncWindowToCursorDuringDrag(double curW, double curH)
    {
        double denomW = Math.Max(1.0, ExpandedCapsuleWidth - _dragStartWidth);
        double growProgress = _dragStartWidth >= ExpandedCapsuleWidth - 1.0
            ? 1.0
            : Math.Clamp((curW - _dragStartWidth) / denomW, 0.0, 1.0);

        // Smoothly bias the anchor ratio inward when pulling off Left/Right screen edges
        // so the blooming 228px capsule grows gracefully onto the screen with 0.00px initial jump!
        double targetRatioX = _dragOriginDockSide switch
        {
            FloatingDockSide.Right => Math.Max(_startGrabRatioX, 0.72),
            FloatingDockSide.Left => Math.Min(_startGrabRatioX, 0.28),
            _ => _startGrabRatioX,
        };
        double effectiveRatioX = _startGrabRatioX + (targetRatioX - _startGrabRatioX) * growProgress;

        double offX = (CanvasWidth - curW) / 2.0;
        double offY = (CanvasHeight - curH) / 2.0;

        Left = _lastCursorDipX - offX - effectiveRatioX * curW;
        Top = _lastCursorDipY - offY - _startGrabRatioY * curH;
    }

    private void CapsuleRoot_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown) return;
        FinishPointerDrag();
        e.Handled = true;
    }

    private void CapsuleRoot_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown) return;
        FinishPointerDrag();
    }

    private void CancelPointerDragState()
    {
        _isPointerDown = false;
        if (_isDraggingActive)
        {
            _isDraggingActive = false;
            AnimateDragLift(lifted: false);
        }
        if (CapsuleRoot.IsMouseCaptured)
        {
            CapsuleRoot.ReleaseMouseCapture();
        }
    }

    private void FinishPointerDrag()
    {
        bool wasDragging = _isDraggingActive;
        _isPointerDown = false;
        _isDraggingActive = false;

        if (CapsuleRoot.IsMouseCaptured)
        {
            CapsuleRoot.ReleaseMouseCapture();
        }

        if (wasDragging)
        {
            AnimateDragLift(lifted: false);
            EvaluateSnapAfterDrag();
        }
        else if (_dockSide != FloatingDockSide.None && !_pinExpanded)
        {
            if (_currentStage == FloatingCapsuleStage.MicroGauge && CapsuleRoot.IsMouseOver)
            {
                _hoverExpandTimer.Stop();
                _hoverExpandTimer.Start();
            }
            else if (!CapsuleRoot.IsMouseOver && !(CapsuleContextMenu?.IsOpen ?? false))
            {
                _collapseTimer.Stop();
                _collapseTimer.Start();
            }
        }
    }

    private void EvaluateSnapAfterDrag()
    {
        ClearWindowPositionAnimations();
        var area = GetCurrentMonitorBoundsDip();
        double capW = CapsuleRoot.ActualWidth > 10 ? CapsuleRoot.ActualWidth : ExpandedCapsuleWidth;
        double capH = CapsuleRoot.ActualHeight > 10 ? CapsuleRoot.ActualHeight : ExpandedCapsuleHeight;

        var (oldOffX, oldOffY) = GetCapsuleOffsetInsideWindow(FloatingDockSide.None, capW, capH);
        double capsuleScreenLeft = Left + oldOffX;
        double capsuleScreenRight = capsuleScreenLeft + capW;
        double capsuleScreenTop = Top + oldOffY;

        FloatingDockSide newSide;
        if (capsuleScreenLeft <= area.Left + SnapThresholdDip)
        {
            newSide = FloatingDockSide.Left;
        }
        else if (capsuleScreenRight >= area.Right - SnapThresholdDip)
        {
            newSide = FloatingDockSide.Right;
        }
        else if (capsuleScreenTop <= area.Top + SnapThresholdDip)
        {
            newSide = FloatingDockSide.Top;
        }
        else
        {
            newSide = FloatingDockSide.None;
        }

        _dockSide = newSide;
        ApplyDockAlignmentLayout();

        int physX;
        int physY;

        if (_dockSide != FloatingDockSide.None)
        {
            // Compensate internal alignment shift inside the 252×120 window first so the magnetic glide starts seamlessly
            var (newOffX, newOffY) = GetCapsuleOffsetInsideWindow(_dockSide, capW, capH);
            Left = capsuleScreenLeft - newOffX;
            Top = capsuleScreenTop - newOffY;

            var (dockedLeft, dockedTop) = ComputeDockedWindowPosition(_dockSide, area);
            (physX, physY) = CapturePhysicalPositionForSave(dockedLeft, dockedTop);
            AlignWindowToDockedEdge(area, animateSnap: true);
        }
        else
        {
            double clampedPillLeft = Math.Clamp(
                capsuleScreenLeft,
                area.Left + 2.0,
                Math.Max(area.Left + 2.0, area.Right - ExpandedCapsuleWidth - 2.0));
            double clampedPillTop = Math.Clamp(
                capsuleScreenTop,
                area.Top + 2.0,
                Math.Max(area.Top + 2.0, area.Bottom - ExpandedCapsuleHeight - 2.0));

            var (newOffX, newOffY) = GetCapsuleOffsetInsideWindow(FloatingDockSide.None, ExpandedCapsuleWidth, ExpandedCapsuleHeight);
            Left = clampedPillLeft - newOffX;
            Top = clampedPillTop - newOffY;
            (physX, physY) = CapturePhysicalPositionForSave(Left, Top);
        }

        int savedEdge = (int)_dockSide;
        _store.UpdateSettings(s =>
        {
            s.HasSavedFloatingPosition = true;
            s.FloatingPositionIsPhysicalPx = true;
            s.FloatingLeft = physX;
            s.FloatingTop = physY;
            s.FloatingDockEdge = savedEdge;
        });

        if (_dockSide != FloatingDockSide.None && !_pinExpanded)
        {
            if (!CapsuleRoot.IsMouseOver)
            {
                _collapseTimer.Stop();
                _collapseTimer.Start();
            }
            else if (_triFoldMode)
            {
                // Settle smoothly from Stage 3 drag bloom into Stage 2 vertical/top digital capsule while hovered
                _collapseTimer.Stop();
                SetCapsuleStage(FloatingCapsuleStage.CompactDigital, animate: true, useSpring: false, realignWindow: false);
            }
        }
    }

    private void CapsuleContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _hoverExpandTimer.Stop();
        _collapseTimer.Stop();
        SyncOpacityControls(_shellOpacity);
        SyncFoldModeMenuChecks();

        if (_currentStage == FloatingCapsuleStage.MicroGauge)
        {
            SetCapsuleStage(FloatingCapsuleStage.CompactDigital, animate: true, useSpring: false);
        }
    }

    private void CapsuleContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        FlushOpacitySettingIfDirty();
        if (!IsVisible || _isClosed) return;
        if (_dockSide != FloatingDockSide.None && !_pinExpanded && !CapsuleRoot.IsMouseOver)
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSyncingSlider || !IsInitialized) return;
        SetCapsuleOpacity(e.NewValue / 100.0, persist: true);
    }

    private void OpacityPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn &&
            btn.Tag is string raw &&
            double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val))
        {
            SetCapsuleOpacity(val, persist: true);
        }
    }

    private void SelectTriFoldMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncingModeMenu) return;
        ApplyFoldModeChoice(triFold: true);
    }

    private void SelectClassicFoldMode_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncingModeMenu) return;
        ApplyFoldModeChoice(triFold: false);
    }

    private void ApplyFoldModeChoice(bool triFold)
    {
        _triFoldMode = triFold;
        if (_pinExpanded)
        {
            _pinExpanded = false;
        }
        SyncFoldModeMenuChecks();
        _store.UpdateSettings(s =>
        {
            s.FloatingTriFoldMode = _triFoldMode;
            s.FloatingPinExpanded = _pinExpanded;
        });

        if (_dockSide != FloatingDockSide.None)
        {
            var target = CapsuleRoot.IsMouseOver
                ? (_triFoldMode ? FloatingCapsuleStage.CompactDigital : FloatingCapsuleStage.ExpandedLarge)
                : GetRestingStageForCurrentMode();
            SetCapsuleStage(target, animate: true, useSpring: false);
        }
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e) => _showMainCallback();

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => _toggleThemeCallback();

    private void TogglePinExpanded_Click(object sender, RoutedEventArgs e)
    {
        if (_isSyncingModeMenu) return;
        _pinExpanded = PinExpandedMenuItem.IsChecked;
        SyncFoldModeMenuChecks();
        _store.UpdateSettings(s => s.FloatingPinExpanded = _pinExpanded);
        if (_pinExpanded)
        {
            SetCapsuleStage(FloatingCapsuleStage.ExpandedLarge, animate: true, useSpring: false);
        }
        else if (_dockSide != FloatingDockSide.None && !CapsuleRoot.IsMouseOver)
        {
            SetCapsuleStage(GetRestingStageForCurrentMode(), animate: true, useSpring: false);
        }
    }

    private void HideWidget_Click(object sender, RoutedEventArgs e)
    {
        _store.UpdateSettings(s => s.ShowFloatingWidget = false);
        Hide();
    }

    private static SolidColorBrush MakeBrush(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateVerticalGradient(params (double Offset, string Hex)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0.0),
            EndPoint = new Point(0.5, 1.0),
        };
        foreach (var (offset, hex) in stops)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            brush.GradientStops.Add(new GradientStop(c, offset));
        }
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateHorizontalGradient(params (double Offset, string Hex)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.0, 0.5),
            EndPoint = new Point(1.0, 0.5),
        };
        foreach (var (offset, hex) in stops)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            brush.GradientStops.Add(new GradientStop(c, offset));
        }
        brush.Freeze();
        return brush;
    }
}
