using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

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
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONUP = 0x0202;

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private const int DWMWA_EXCLUDED_FROM_PEEK = 12;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_ROUNDSMALL = 3;
    private const int DWMSBT_TRANSIENTWINDOW = 3;

    private static readonly Dictionary<IntPtr, ResizeDragState> HookedWindows = new();

    private sealed class ResizeDragState
    {
        public required Window Window;
        public required bool CanResize;
        public int ActiveEdge; // 0 = none, 1..8 = edge/corner
        public POINT StartMouseScreen;
        public RECT StartWinRect;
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
    private struct RECT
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
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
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
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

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

    public static void HandleTitleBarDrag(Window window, MouseButtonEventArgs e, bool allowMaximizeToggle = false)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // If cursor is on the 6px outer resize perimeter, let the resize handler own it
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero && HookedWindows.TryGetValue(hwnd, out var st) && st.CanResize && !IsZoomed(hwnd))
        {
            if (GetCursorPos(out var pt) && DetectResizeZone(hwnd, pt) != 0)
                return;
        }

        if (e.OriginalSource is DependencyObject dep)
        {
            DependencyObject? cur = dep;
            while (cur != null && cur != window)
            {
                if (cur is ButtonBase or System.Windows.Controls.TextBox or System.Windows.Controls.ComboBox)
                    return;
                cur = VisualTreeHelper.GetParent(cur);
            }
        }

        if (allowMaximizeToggle && e.ClickCount == 2)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { window.DragMove(); } catch { }
        }
    }

    public static void ApplyFrostedGlass(Window window, bool isDarkMode, bool smallCorners = false)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero) return;

        IntPtr hwnd = helper.Handle;
        bool canResize = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip;

        var source = HwndSource.FromHwnd(hwnd);
        if (source != null)
        {
            if (source.CompositionTarget != null)
            {
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
            }

            if (!HookedWindows.ContainsKey(hwnd))
            {
                var state = new ResizeDragState
                {
                    Window = window,
                    CanResize = canResize,
                };
                HookedWindows[hwnd] = state;
                window.Closed += (_, _) => HookedWindows.Remove(hwnd);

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

    // 1=L, 2=R, 3=T, 4=TL, 5=TR, 6=B, 7=BL, 8=BR
    private static int DetectResizeZone(IntPtr hwnd, POINT pt)
    {
        if (!GetWindowRect(hwnd, out var rc)) return 0;
        const int grip = 7;
        const int corner = 14;

        bool left = pt.X >= rc.Left && pt.X < rc.Left + grip;
        bool right = pt.X <= rc.Right && pt.X > rc.Right - grip;
        bool top = pt.Y >= rc.Top && pt.Y < rc.Top + grip;
        bool bottom = pt.Y <= rc.Bottom && pt.Y > rc.Bottom - grip;

        bool cLeft = pt.X >= rc.Left && pt.X < rc.Left + corner;
        bool cRight = pt.X <= rc.Right && pt.X > rc.Right - corner;
        bool cTop = pt.Y >= rc.Top && pt.Y < rc.Top + corner;
        bool cBottom = pt.Y <= rc.Bottom && pt.Y > rc.Bottom - corner;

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

        if (msg == WM_GETMINMAXINFO)
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMaxPosition.X = Math.Abs(mi.rcWork.Left - mi.rcMonitor.Left);
                mmi.ptMaxPosition.Y = Math.Abs(mi.rcWork.Top - mi.rcMonitor.Top);
                mmi.ptMaxSize.X = Math.Abs(mi.rcWork.Right - mi.rcWork.Left);
                mmi.ptMaxSize.Y = Math.Abs(mi.rcWork.Bottom - mi.rcWork.Top);
                Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (!state.CanResize || IsZoomed(hwnd))
            return IntPtr.Zero;

        if (msg == WM_SETCURSOR)
        {
            if (state.ActiveEdge != 0)
            {
                IntPtr cur = GetResizeCursor(state.ActiveEdge);
                if (cur != IntPtr.Zero) { SetCursor(cur); handled = true; return new IntPtr(1); }
            }
            else if (GetCursorPos(out var pt))
            {
                int zone = DetectResizeZone(hwnd, pt);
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
                int zone = DetectResizeZone(hwnd, pt);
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
            if (GetCursorPos(out var pt))
            {
                var dpi = VisualTreeHelper.GetDpi(state.Window);
                int minW = (int)Math.Round((state.Window.MinWidth > 0 ? state.Window.MinWidth : 360) * dpi.DpiScaleX);
                int minH = (int)Math.Round((state.Window.MinHeight > 0 ? state.Window.MinHeight : 260) * dpi.DpiScaleY);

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
