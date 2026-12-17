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
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_SYSMENU = 0x00080000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCHITTEST = 0x0084;

    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_ROUNDSMALL = 3;
    private const int DWMSBT_TRANSIENTWINDOW = 3;

    private static readonly HashSet<IntPtr> HookedHandles = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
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
    private struct NCCALCSIZE_PARAMS
    {
        public RECT rgrc0;
        public RECT rgrc1;
        public RECT rgrc2;
        public IntPtr lppos;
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
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    public static void HandleTitleBarDrag(Window window, MouseButtonEventArgs e, bool allowMaximizeToggle = false)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // Ignore clicks originating inside interactive buttons/inputs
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

            if (HookedHandles.Add(hwnd))
            {
                window.Closed += (_, _) => HookedHandles.Remove(hwnd);
                source.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                    CustomChromeWndProc(h, msg, wParam, lParam, canResize, ref handled));

                // Strip WS_CAPTION and WS_SYSMENU completely so Win11 DWM never paints a 30px top caption grey strip!
                int style = GetWindowLong(hwnd, GWL_STYLE);
                int newStyle = style & ~(WS_CAPTION | WS_SYSMENU);
                if (canResize)
                {
                    newStyle |= WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;
                }
                else
                {
                    newStyle &= ~WS_THICKFRAME;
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

        int backdrop = DWMSBT_TRANSIENTWINDOW; // True Win11 Frosted Acrylic Glass
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

        int borderColor = isDarkMode ? 0x00443B32 : 0x00DFD5C8;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
    }

    private static IntPtr CustomChromeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, bool canResize, ref bool handled)
    {
        if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero)
        {
            if (IsZoomed(hwnd))
            {
                var nccsp = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(lParam);
                IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
                {
                    nccsp.rgrc0 = mi.rcWork;
                    Marshal.StructureToPtr(nccsp, lParam, fDeleteOld: false);
                }
            }
            // Returning 0 with handled = true makes 100% of the window client area (0px top non-client grey bar!)
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_NCHITTEST && canResize && !IsZoomed(hwnd))
        {
            if (GetWindowRect(hwnd, out var rc))
            {
                long lp = lParam.ToInt64();
                int x = (short)(lp & 0xFFFF);
                int y = (short)((lp >> 16) & 0xFFFF);

                const int grip = 7;
                const int corner = 14;

                bool left = x >= rc.Left && x < rc.Left + grip;
                bool right = x <= rc.Right && x > rc.Right - grip;
                bool top = y >= rc.Top && y < rc.Top + grip;
                bool bottom = y <= rc.Bottom && y > rc.Bottom - grip;

                bool cLeft = x >= rc.Left && x < rc.Left + corner;
                bool cRight = x <= rc.Right && x > rc.Right - corner;
                bool cTop = y >= rc.Top && y < rc.Top + corner;
                bool cBottom = y <= rc.Bottom && y > rc.Bottom - corner;

                if ((top && cLeft) || (left && cTop)) { handled = true; return new IntPtr(HTTOPLEFT); }
                if ((top && cRight) || (right && cTop)) { handled = true; return new IntPtr(HTTOPRIGHT); }
                if ((bottom && cLeft) || (left && cBottom)) { handled = true; return new IntPtr(HTBOTTOMLEFT); }
                if ((bottom && cRight) || (right && cBottom)) { handled = true; return new IntPtr(HTBOTTOMRIGHT); }
                if (left) { handled = true; return new IntPtr(HTLEFT); }
                if (right) { handled = true; return new IntPtr(HTRIGHT); }
                if (top) { handled = true; return new IntPtr(HTTOP); }
                if (bottom) { handled = true; return new IntPtr(HTBOTTOM); }
            }
        }

        return IntPtr.Zero;
    }
}
