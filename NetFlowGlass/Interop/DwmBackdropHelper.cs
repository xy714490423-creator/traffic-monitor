using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace NetFlowGlass.Interop;

public static class DwmBackdropHelper
{
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_SYSMENU = 0x00080000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const uint GA_ROOTOWNER = 3;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_CAPTURECHANGED = 0x0215;
    private const long MK_LBUTTON = 0x0001;

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;

    private const uint ABM_GETSTATE = 0x00000004;
    private const uint ABM_GETTASKBARPOS = 0x00000005;
    private const ulong ABS_AUTOHIDE = 0x00000001;
    private const uint ABE_LEFT = 0;
    private const uint ABE_TOP = 1;
    private const uint ABE_RIGHT = 2;
    private const uint ABE_BOTTOM = 3;

    private const int DWMWA_EXCLUDED_FROM_PEEK = 12;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_ROUNDSMALL = 3;
    private const int DWMSBT_TRANSIENTWINDOW = 3;

    public static bool SupportsSystemBackdrop => Environment.OSVersion.Version.Build >= 22621;

    private static readonly Dictionary<IntPtr, ResizeDragState> HookedWindows = new();

    private sealed class ResizeDragState
    {
        public required Window Window;
        public required bool CanResize;
        public int ActiveEdge; // 0 = none, 1..8 = edge/corner
        public POINT StartMouseScreen;
        public RECT StartWinRect;
        public Action? CancelPendingTearOff;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT : IEquatable<RECT>
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public bool Equals(RECT other) =>
            Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom;

        public override bool Equals(object? obj) => obj is RECT other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);

        public static bool operator ==(RECT left, RECT right) => left.Equals(right);
        public static bool operator !=(RECT left, RECT right) => !left.Equals(right);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>
    /// Marks a top-level floating widget window with WS_EX_TOOLWINDOW (and clears WS_EX_APPWINDOW)
    /// while excluding it from Aero Peek, ensuring it stays 100% invisible in Windows Alt+Tab and Win+Tab.
    /// </summary>
    public static bool ApplyToolWindowStealth(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        int newExStyle = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        if (newExStyle != exStyle)
        {
            SetWindowLong(hwnd, GWL_EXSTYLE, newExStyle);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        int excludePeek = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_EXCLUDED_FROM_PEEK, ref excludePeek, sizeof(int));

        int verifyExStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        return (verifyExStyle & WS_EX_TOOLWINDOW) != 0 && (verifyExStyle & WS_EX_APPWINDOW) == 0;
    }

    /// <summary>
    /// Evaluates Windows Explorer's Alt+Tab switcher eligibility algorithm for a given HWND.
    /// </summary>
    public static bool IsWindowEligibleForAltTab(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            return false;

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_APPWINDOW) != 0)
            return true;

        if ((exStyle & WS_EX_TOOLWINDOW) != 0)
            return false;

        IntPtr hwndWalk = IntPtr.Zero;
        IntPtr hwndTry = GetAncestor(hwnd, GA_ROOTOWNER);
        while (hwndTry != hwndWalk && hwndTry != IntPtr.Zero)
        {
            hwndWalk = hwndTry;
            hwndTry = GetLastActivePopup(hwndWalk);
            if (IsWindowVisible(hwndTry))
                break;
        }

        return hwndWalk == hwnd;
    }

    private static DependencyObject? GetParentObject(DependencyObject child)
    {
        if (child is Visual or Visual3D)
        {
            return VisualTreeHelper.GetParent(child) ?? LogicalTreeHelper.GetParent(child);
        }
        return LogicalTreeHelper.GetParent(child);
    }

    private static bool IsPointOverButton(Window window, POINT screenPt)
    {
        try
        {
            var dipPt = window.PointFromScreen(new Point(screenPt.X, screenPt.Y));
            var hit = VisualTreeHelper.HitTest(window, dipPt);
            DependencyObject? cur = hit?.VisualHit;
            while (cur != null && cur != window)
            {
                if (cur is ButtonBase)
                    return true;
                cur = GetParentObject(cur);
            }
        }
        catch
        {
            // Ignore when PresentationSource is not attached
        }
        return false;
    }

    private static (double ScaleX, double ScaleY) GetMonitorDpiScale(IntPtr monitor)
    {
        try
        {
            if (monitor != IntPtr.Zero &&
                GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 &&
                dpiX > 0 && dpiY > 0)
            {
                return (dpiX / 96.0, dpiY / 96.0);
            }
        }
        catch
        {
            // Fallback to 96 DPI
        }
        return (1.0, 1.0);
    }

    private static bool IsTaskbarAutoHideEnabled()
    {
        try
        {
            var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            ulong state = SHAppBarMessage(ABM_GETSTATE, ref abd).ToUInt64();
            return (state & ABS_AUTOHIDE) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static uint GetTaskbarEdge()
    {
        try
        {
            var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            if (SHAppBarMessage(ABM_GETTASKBARPOS, ref abd) != UIntPtr.Zero)
            {
                return abd.uEdge;
            }
        }
        catch
        {
            // Fallback to bottom edge
        }
        return ABE_BOTTOM;
    }

    private static bool TryGetAdjustedWorkAreaForMonitor(IntPtr monitor, out MONITORINFO mi, out RECT work)
    {
        mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        work = default;
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref mi))
            return false;

        work = mi.rcWork;
        if (work == mi.rcMonitor && IsTaskbarAutoHideEnabled())
        {
            switch (GetTaskbarEdge())
            {
                case ABE_LEFT:
                    if (work.Right - work.Left > 1) work.Left += 1;
                    break;
                case ABE_TOP:
                    if (work.Bottom - work.Top > 1) work.Top += 1;
                    break;
                case ABE_RIGHT:
                    if (work.Right - work.Left > 1) work.Right -= 1;
                    break;
                default: // ABE_BOTTOM or fallback
                    if (work.Bottom - work.Top > 1) work.Bottom -= 1;
                    break;
            }
        }
        return true;
    }

    public static void HandleTitleBarDrag(Window window, MouseButtonEventArgs e, bool allowMaximizeToggle = false)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // If cursor is on the DPI-scaled outer resize perimeter (not over an interactive button), let the resize handler own it
        var hwnd = new WindowInteropHelper(window).Handle;
        ResizeDragState? hookState = null;
        if (hwnd != IntPtr.Zero && HookedWindows.TryGetValue(hwnd, out var st))
        {
            hookState = st;
            if (st.CanResize && !IsZoomed(hwnd) && GetCursorPos(out var pt) &&
                DetectEffectiveResizeZone(hwnd, window, pt) != 0)
            {
                return;
            }
        }

        if (e.OriginalSource is DependencyObject dep)
        {
            DependencyObject? cur = dep;
            while (cur != null && cur != window)
            {
                if (cur is ButtonBase or System.Windows.Controls.TextBox or System.Windows.Controls.ComboBox)
                    return;
                cur = GetParentObject(cur);
            }
        }

        if (allowMaximizeToggle && e.ClickCount == 2)
        {
            hookState?.CancelPendingTearOff?.Invoke();
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        // Smooth Aero tear-off restore when dragging a maximized window
        if (allowMaximizeToggle && window.WindowState == WindowState.Maximized)
        {
            BeginMaximizedAeroTearOff(window, hwnd, e, hookState);
            return;
        }

        try { window.DragMove(); } catch { }
    }

    private static void BeginMaximizedAeroTearOff(Window window, IntPtr hwnd, MouseButtonEventArgs downArgs, ResizeDragState? hookState)
    {
        hookState?.CancelPendingTearOff?.Invoke();

        Point startDip = downArgs.GetPosition(window);
        double grabRatioX = window.ActualWidth > 1.0
            ? Math.Clamp(startDip.X / window.ActualWidth, 0.05, 0.95)
            : 0.5;
        double grabOffsetDipY = Math.Clamp(startDip.Y, 8.0, 40.0);

        double dragMinX = Math.Max(4.0, SystemParameters.MinimumHorizontalDragDistance);
        double dragMinY = Math.Max(4.0, SystemParameters.MinimumVerticalDragDistance);

        bool completed = false;
        MouseEventHandler? onMove = null;
        MouseButtonEventHandler? onUp = null;
        EventHandler? onDeactivated = null;
        Action detachAction = null!;

        detachAction = () =>
        {
            if (completed) return;
            completed = true;
            if (onMove != null) window.PreviewMouseMove -= onMove;
            if (onUp != null) window.PreviewMouseLeftButtonUp -= onUp;
            if (onDeactivated != null) window.Deactivated -= onDeactivated;
            if (hookState != null && ReferenceEquals(hookState.CancelPendingTearOff, detachAction))
            {
                hookState.CancelPendingTearOff = null;
            }
        };

        onUp = (_, _) => detachAction();
        onDeactivated = (_, _) => detachAction();
        onMove = (_, moveArgs) =>
        {
            if (completed) return;
            if (moveArgs.LeftButton != MouseButtonState.Pressed || window.WindowState != WindowState.Maximized)
            {
                detachAction();
                return;
            }

            Point curDip = moveArgs.GetPosition(window);
            if (Math.Abs(curDip.X - startDip.X) < dragMinX && Math.Abs(curDip.Y - startDip.Y) < dragMinY)
                return;

            detachAction();

            if (!GetCursorPos(out var curPx))
                return;

            IntPtr targetMon = MonitorFromPoint(curPx, MONITOR_DEFAULTTONEAREST);
            var (targetScaleX, targetScaleY) = GetMonitorDpiScale(targetMon);

            window.WindowState = WindowState.Normal;

            IntPtr effectiveHwnd = hwnd != IntPtr.Zero ? hwnd : new WindowInteropHelper(window).Handle;
            if (effectiveHwnd != IntPtr.Zero && GetWindowRect(effectiveHwnd, out var restoredRc))
            {
                IntPtr restoredMon = MonitorFromWindow(effectiveHwnd, MONITOR_DEFAULTTONEAREST);
                var (restoredScaleX, restoredScaleY) = GetMonitorDpiScale(restoredMon);

                double ratioScaleX = restoredScaleX > 0 ? targetScaleX / restoredScaleX : 1.0;
                double ratioScaleY = restoredScaleY > 0 ? targetScaleY / restoredScaleY : 1.0;

                int wPx = Math.Max(1, restoredRc.Right - restoredRc.Left);
                int hPx = Math.Max(1, restoredRc.Bottom - restoredRc.Top);
                int expectedWPx = Math.Max(1, (int)Math.Round(wPx * ratioScaleX));
                int expectedHPx = Math.Max(1, (int)Math.Round(hPx * ratioScaleY));

                int grabPxX = (int)Math.Round(expectedWPx * grabRatioX);
                int grabPxY = Math.Clamp(
                    (int)Math.Round(grabOffsetDipY * targetScaleY),
                    8,
                    Math.Max(8, Math.Min(expectedHPx - 8, (int)Math.Round(40.0 * targetScaleY))));

                SetWindowPos(
                    effectiveHwnd,
                    IntPtr.Zero,
                    curPx.X - grabPxX,
                    curPx.Y - grabPxY,
                    0,
                    0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

                // Re-query once WM_DPICHANGED settles and apply a corrective move if the window shifted/rescaled
                if (GetWindowRect(effectiveHwnd, out var afterRc))
                {
                    int afterW = Math.Max(1, afterRc.Right - afterRc.Left);
                    int afterH = Math.Max(1, afterRc.Bottom - afterRc.Top);
                    int correctedGrabPxX = (int)Math.Round(afterW * grabRatioX);
                    int correctedGrabPxY = Math.Clamp(
                        (int)Math.Round(grabOffsetDipY * targetScaleY),
                        8,
                        Math.Max(8, Math.Min(afterH - 8, (int)Math.Round(40.0 * targetScaleY))));

                    if (Math.Abs((curPx.X - afterRc.Left) - afterW * grabRatioX) > 4 ||
                        Math.Abs((curPx.Y - afterRc.Top) - correctedGrabPxY) > 4)
                    {
                        SetWindowPos(
                            effectiveHwnd,
                            IntPtr.Zero,
                            curPx.X - correctedGrabPxX,
                            curPx.Y - correctedGrabPxY,
                            0,
                            0,
                            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                }
            }

            try { window.DragMove(); } catch { }
        };

        if (hookState != null)
        {
            hookState.CancelPendingTearOff = detachAction;
        }

        window.PreviewMouseMove += onMove;
        window.PreviewMouseLeftButtonUp += onUp;
        window.Deactivated += onDeactivated;
    }

    public static void ApplyFrostedGlass(Window window, bool isDarkMode, bool smallCorners = false)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero) return;

        IntPtr hwnd = helper.Handle;
        bool canResize = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;
        int osBuild = Environment.OSVersion.Version.Build;
        bool supportsBackdrop = osBuild >= 22621;

        var source = HwndSource.FromHwnd(hwnd);
        if (source != null)
        {
            if (source.CompositionTarget != null)
            {
                source.CompositionTarget.BackgroundColor = supportsBackdrop
                    ? Colors.Transparent
                    : (isDarkMode ? Color.FromRgb(0x13, 0x17, 0x20) : Color.FromRgb(0xF4, 0xF7, 0xFC));
            }

            if (!HookedWindows.ContainsKey(hwnd))
            {
                var state = new ResizeDragState
                {
                    Window = window,
                    CanResize = canResize,
                };
                HookedWindows[hwnd] = state;
                window.Closed += (_, _) =>
                {
                    state.CancelPendingTearOff?.Invoke();
                    HookedWindows.Remove(hwnd);
                };

                source.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                    CustomChromeWndProc(h, msg, wParam, lParam, state, ref handled));

                // Strip WS_CAPTION, WS_SYSMENU, AND WS_THICKFRAME!
                // Win11 udwm.dll paints a 4-sided (7, 30, 7, 7) non-client frame box on DWMSBT_TRANSIENTWINDOW
                // whenever WS_THICKFRAME is set. Stripping WS_THICKFRAME makes the frosted glass 100% edge-to-edge uniform!
                int style = GetWindowLong(hwnd, GWL_STYLE);
                int newStyle = style & ~(WS_CAPTION | WS_SYSMENU | WS_THICKFRAME);
                if (canResize)
                {
                    newStyle |= WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
                }

                SetWindowLong(hwnd, GWL_STYLE, newStyle);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
        }

        if (supportsBackdrop)
        {
            var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int darkVal = isDarkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            int cornerPref = smallCorners ? DWMWCP_ROUNDSMALL : DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

            int backdrop = DWMSBT_TRANSIENTWINDOW;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

            int borderColor = isDarkMode ? 0x00443B32 : 0x00DFD5C8;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        else
        {
            // Windows 10 / Windows 11 21H2 fallback (build < 22621):
            // Never enable sheet-of-glass (-1) or DWMWA_SYSTEMBACKDROP_TYPE without Win11 22H2+ DWM acrylic support.
            var fallbackColor = isDarkMode ? Color.FromRgb(0x13, 0x17, 0x20) : Color.FromRgb(0xF4, 0xF7, 0xFC);
            var fallbackBrush = new SolidColorBrush(fallbackColor);
            fallbackBrush.Freeze();
            window.Background = fallbackBrush;

            var shadowMargins = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 0, cyBottomHeight = 1 };
            DwmExtendFrameIntoClientArea(hwnd, ref shadowMargins);

            if (osBuild >= 19041)
            {
                int darkVal = isDarkMode ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
            }

            if (osBuild >= 22000)
            {
                int cornerPref = smallCorners ? DWMWCP_ROUNDSMALL : DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                int borderColor = isDarkMode ? 0x00443B32 : 0x00DFD5C8;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
        }
    }

    // 1=L, 2=R, 3=T, 4=TL, 5=TR, 6=B, 7=BL, 8=BR
    private static int DetectResizeZone(IntPtr hwnd, POINT pt)
    {
        if (!GetWindowRect(hwnd, out var rc)) return 0;
        if (pt.X < rc.Left || pt.X >= rc.Right || pt.Y < rc.Top || pt.Y >= rc.Bottom) return 0;

        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var (scaleX, scaleY) = GetMonitorDpiScale(hMon);
        double dpiScale = Math.Max(1.0, Math.Max(scaleX, scaleY));
        int grip = Math.Max(4, (int)Math.Round(7 * dpiScale));
        int corner = Math.Max(8, (int)Math.Round(14 * dpiScale));

        bool left = pt.X < rc.Left + grip;
        bool right = pt.X >= rc.Right - grip;
        bool top = pt.Y < rc.Top + grip;
        bool bottom = pt.Y >= rc.Bottom - grip;

        bool cLeft = pt.X < rc.Left + corner;
        bool cRight = pt.X >= rc.Right - corner;
        bool cTop = pt.Y < rc.Top + corner;
        bool cBottom = pt.Y >= rc.Bottom - corner;

        if ((top && cLeft) || (left && cTop)) return 4;
        if ((top && cRight) || (right && cTop)) return 5;
        if ((bottom && cLeft) || (left && cBottom)) return 7;
        if ((bottom && cRight) || (right && cBottom)) return 8;
        if (left) return 1;
        if (right) return 2;
        if (top) return 3;
        if (bottom) return 6;
        return 0;
    }

    private static int DetectEffectiveResizeZone(IntPtr hwnd, Window window, POINT pt)
    {
        int zone = DetectResizeZone(hwnd, pt);
        if (zone != 0 && IsPointOverButton(window, pt))
        {
            return 0;
        }
        return zone;
    }

    private static IntPtr GetResizeCursor(int zone)
    {
        int idc = zone switch
        {
            1 or 2 => 32644, // IDC_SIZEWE
            3 or 6 => 32645, // IDC_SIZENS
            4 or 8 => 32642, // IDC_SIZENWSE
            5 or 7 => 32643, // IDC_SIZENESW
            _ => 0,
        };
        return idc != 0 ? LoadCursor(IntPtr.Zero, new IntPtr(idc)) : IntPtr.Zero;
    }

    private static IntPtr CustomChromeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ResizeDragState state, ref bool handled)
    {
        if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_CAPTURECHANGED)
        {
            state.ActiveEdge = 0;
            return IntPtr.Zero;
        }

        if (msg == WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (TryGetAdjustedWorkAreaForMonitor(hMon, out var mi, out var work))
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

                int workW = Math.Max(1, work.Right - work.Left);
                int workH = Math.Max(1, work.Bottom - work.Top);

                mmi.ptMaxPosition.X = work.Left - mi.rcMonitor.Left;
                mmi.ptMaxPosition.Y = work.Top - mi.rcMonitor.Top;
                mmi.ptMaxSize.X = workW;
                mmi.ptMaxSize.Y = workH;
                mmi.ptMaxTrackSize.X = Math.Max(mmi.ptMaxTrackSize.X, workW);
                mmi.ptMaxTrackSize.Y = Math.Max(mmi.ptMaxTrackSize.Y, workH);

                var (scaleX, scaleY) = GetMonitorDpiScale(hMon);
                if (double.IsFinite(state.Window.MinWidth) && state.Window.MinWidth > 0)
                {
                    mmi.ptMinTrackSize.X = (int)Math.Ceiling(state.Window.MinWidth * scaleX);
                }
                if (double.IsFinite(state.Window.MinHeight) && state.Window.MinHeight > 0)
                {
                    mmi.ptMinTrackSize.Y = (int)Math.Ceiling(state.Window.MinHeight * scaleY);
                }

                Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
                handled = true;
                return IntPtr.Zero;
            }
        }

        if (msg == WM_WINDOWPOSCHANGING && IsZoomed(hwnd) && !IsIconic(hwnd) && lParam != IntPtr.Zero)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            bool moving = (wp.flags & SWP_NOMOVE) == 0;
            bool sizing = (wp.flags & SWP_NOSIZE) == 0;

            if ((moving || sizing) && !(moving && wp.x <= -30000 && wp.y <= -30000))
            {
                IntPtr targetMon = moving
                    ? MonitorFromPoint(new POINT { X = wp.x + 32, Y = wp.y + 32 }, MONITOR_DEFAULTTONEAREST)
                    : MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

                if (targetMon == IntPtr.Zero)
                    targetMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

                if (TryGetAdjustedWorkAreaForMonitor(targetMon, out _, out var work))
                {
                    int targetW = Math.Max(1, work.Right - work.Left);
                    int targetH = Math.Max(1, work.Bottom - work.Top);

                    if (moving)
                    {
                        wp.x = work.Left;
                        wp.y = work.Top;
                    }
                    if (sizing)
                    {
                        wp.cx = targetW;
                        wp.cy = targetH;
                    }
                    else if (moving && GetWindowRect(hwnd, out var curRc) &&
                             ((curRc.Right - curRc.Left) != targetW || (curRc.Bottom - curRc.Top) != targetH))
                    {
                        wp.cx = targetW;
                        wp.cy = targetH;
                        wp.flags &= ~SWP_NOSIZE;
                    }

                    Marshal.StructureToPtr(wp, lParam, fDeleteOld: false);
                }
            }
            return IntPtr.Zero;
        }

        if (!state.CanResize || IsZoomed(hwnd))
        {
            if (state.ActiveEdge != 0)
            {
                state.ActiveEdge = 0;
                ReleaseCapture();
            }
            return IntPtr.Zero;
        }

        if (msg == WM_SETCURSOR)
        {
            if (state.ActiveEdge != 0)
            {
                IntPtr cur = GetResizeCursor(state.ActiveEdge);
                if (cur != IntPtr.Zero) { SetCursor(cur); handled = true; return new IntPtr(1); }
            }
            else if (GetCursorPos(out var pt))
            {
                int zone = DetectEffectiveResizeZone(hwnd, state.Window, pt);
                if (zone != 0)
                {
                    IntPtr cur = GetResizeCursor(zone);
                    if (cur != IntPtr.Zero) { SetCursor(cur); handled = true; return new IntPtr(1); }
                }
            }
        }
        else if (msg == WM_LBUTTONDOWN)
        {
            if (GetCursorPos(out var pt))
            {
                int zone = DetectEffectiveResizeZone(hwnd, state.Window, pt);
                if (zone != 0 && GetWindowRect(hwnd, out var rc))
                {
                    state.ActiveEdge = zone;
                    state.StartMouseScreen = pt;
                    state.StartWinRect = rc;
                    SetCapture(hwnd);
                    IntPtr cur = GetResizeCursor(zone);
                    if (cur != IntPtr.Zero) SetCursor(cur);
                    handled = true;
                    return IntPtr.Zero;
                }
            }
        }
        else if (msg == WM_MOUSEMOVE && state.ActiveEdge != 0)
        {
            if ((wParam.ToInt64() & MK_LBUTTON) == 0)
            {
                state.ActiveEdge = 0;
                ReleaseCapture();
                return IntPtr.Zero;
            }

            if (GetCursorPos(out var pt))
            {
                var (scaleX, scaleY) = GetMonitorDpiScale(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST));
                double minWidthDip = double.IsFinite(state.Window.MinWidth) && state.Window.MinWidth > 0
                    ? state.Window.MinWidth
                    : 360.0;
                double minHeightDip = double.IsFinite(state.Window.MinHeight) && state.Window.MinHeight > 0
                    ? state.Window.MinHeight
                    : 260.0;
                int minW = (int)Math.Ceiling(minWidthDip * scaleX);
                int minH = (int)Math.Ceiling(minHeightDip * scaleY);

                int dx = pt.X - state.StartMouseScreen.X;
                int dy = pt.Y - state.StartMouseScreen.Y;
                int l = state.StartWinRect.Left;
                int t = state.StartWinRect.Top;
                int r = state.StartWinRect.Right;
                int b = state.StartWinRect.Bottom;

                int z = state.ActiveEdge;
                if (z is 1 or 4 or 7) l = Math.Min(r - minW, l + dx);
                if (z is 2 or 5 or 8) r = Math.Max(l + minW, r + dx);
                if (z is 3 or 4 or 5) t = Math.Min(b - minH, t + dy);
                if (z is 6 or 7 or 8) b = Math.Max(t + minH, b + dy);

                SetWindowPos(hwnd, IntPtr.Zero, l, t, r - l, b - t, SWP_NOZORDER | SWP_NOACTIVATE);
                handled = true;
                return IntPtr.Zero;
            }
        }
        else if (msg == WM_LBUTTONUP && state.ActiveEdge != 0)
        {
            state.ActiveEdge = 0;
            ReleaseCapture();
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }
}
