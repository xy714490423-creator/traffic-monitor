using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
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

public partial class FloatingSpeedWindow : Window
{
    private const double ExpandedWidth = 206.0;
    private const double ExpandedHeight = 56.0;
    private const double CollapsedSideWidth = 74.0;
    private const double CollapsedSideHeight = 46.0;
    private const double CollapsedTopWidth = 136.0;
    private const double CollapsedTopHeight = 28.0;
    private const double SnapThresholdDip = 18.0;

    private readonly ConfigAndHistoryStore _store;
    private readonly Action _showMainCallback;
    private readonly Action _toggleThemeCallback;
    private readonly DispatcherTimer _collapseTimer;

    private FloatingDockSide _dockSide;
    private bool _pinExpanded;
    private bool _isCollapsed;
    private bool _isDragging;

    public FloatingSpeedWindow(ConfigAndHistoryStore store, Action showMainCallback, Action toggleThemeCallback)
    {
        InitializeComponent();
        _store = store;
        _showMainCallback = showMainCallback;
        _toggleThemeCallback = toggleThemeCallback;

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!_isDragging && !IsMouseOver && _dockSide != FloatingDockSide.None && !_pinExpanded)
            {
                SetCollapsedVisualState(true);
            }
        };

        var s = _store.GetSettings();
        _dockSide = (FloatingDockSide)Math.Clamp(s.FloatingDockEdge, 0, 3);
        _pinExpanded = s.FloatingPinExpanded;
        PinExpandedMenuItem.IsChecked = _pinExpanded;

        WindowStartupLocation = WindowStartupLocation.Manual;
        if (s.FloatingLeft >= -20 && s.FloatingTop >= -20 &&
            s.FloatingLeft < SystemParameters.VirtualScreenWidth - 30 &&
            s.FloatingTop < SystemParameters.VirtualScreenHeight - 20)
        {
            Left = s.FloatingLeft;
            Top = s.FloatingTop;
        }
        else
        {
            Left = SystemParameters.WorkArea.Right - ExpandedWidth - 20;
            Top = SystemParameters.WorkArea.Bottom - ExpandedHeight - 24;
            _dockSide = FloatingDockSide.None;
        }

        SourceInitialized += (_, _) =>
        {
            DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark, smallCorners: true);
            if (_dockSide != FloatingDockSide.None && !_pinExpanded)
            {
                SetCollapsedVisualState(true);
            }
            else
            {
                AlignToDockedEdge(collapsed: false);
            }
        };
    }

    public void UpdateMetrics(long downBps, long upBps, long todayDownBytes, long todayUpBytes)
    {
        LiveUpText.Text = FormatUtils.FormatWidgetSpeed(upBps);
        LiveDownText.Text = FormatUtils.FormatWidgetSpeed(downBps);

        TodayUpText.Text = FormatUtils.FormatWidgetTotalBytes(todayUpBytes);
        TodayDownText.Text = FormatUtils.FormatWidgetTotalBytes(todayDownBytes);

        string compactUp = FormatUtils.FormatCompactDockSpeed(upBps);
        string compactDown = FormatUtils.FormatCompactDockSpeed(downBps);
        DockSideUpText.Text = compactUp;
        DockSideDownText.Text = compactDown;
        DockTopUpText.Text = compactUp;
        DockTopDownText.Text = compactDown;
    }

    /// <summary>
    /// Helper for automated visual screenshot verification of both Expanded and Collapsed states.
    /// </summary>
    public void ForceVisualModeForPreview(FloatingDockSide side, bool collapsed)
    {
        _dockSide = side;
        SetCollapsedVisualState(collapsed);
    }

    private Rect GetCurrentMonitorBoundsDip()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            int pxCenterX = (int)Math.Round((Left + Width / 2.0) * scaleX);
            int pxCenterY = (int)Math.Round((Top + Height / 2.0) * scaleY);
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pxCenterX, pxCenterY));
            var b = screen.WorkingArea;

            return new Rect(
                b.Left / scaleX,
                b.Top / scaleY,
                b.Width / scaleX,
                b.Height / scaleY);
        }
        catch
        {
            return SystemParameters.WorkArea;
        }
    }

    private void SetCollapsedVisualState(bool collapse)
    {
        if (_dockSide == FloatingDockSide.None || _pinExpanded)
            collapse = false;

        _isCollapsed = collapse;
        var area = GetCurrentMonitorBoundsDip();

        if (!collapse)
        {
            ExpandedPanel.Visibility = Visibility.Visible;
            CollapsedSidePanel.Visibility = Visibility.Collapsed;
            CollapsedTopPanel.Visibility = Visibility.Collapsed;

            Width = ExpandedWidth;
            Height = ExpandedHeight;
            AlignToDockedEdge(collapsed: false, area);
            return;
        }

        ExpandedPanel.Visibility = Visibility.Collapsed;

        if (_dockSide == FloatingDockSide.Top)
        {
            CollapsedSidePanel.Visibility = Visibility.Collapsed;
            CollapsedTopPanel.Visibility = Visibility.Visible;
            Width = CollapsedTopWidth;
            Height = CollapsedTopHeight;
        }
        else
        {
            CollapsedTopPanel.Visibility = Visibility.Collapsed;
            CollapsedSidePanel.Visibility = Visibility.Visible;
            SideAccentBar.HorizontalAlignment = _dockSide == FloatingDockSide.Right
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Right;
            Width = CollapsedSideWidth;
            Height = CollapsedSideHeight;
        }

        AlignToDockedEdge(collapsed: true, area);
    }

    private void AlignToDockedEdge(bool collapsed, Rect? precomputedArea = null)
    {
        if (_dockSide == FloatingDockSide.None) return;
        var area = precomputedArea ?? GetCurrentMonitorBoundsDip();

        switch (_dockSide)
        {
            case FloatingDockSide.Left:
                Left = area.Left;
                Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
                break;
            case FloatingDockSide.Right:
                Left = area.Right - Width;
                Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
                break;
            case FloatingDockSide.Top:
                Top = area.Top;
                Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
                break;
        }
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        _collapseTimer.Stop();
        if (_isCollapsed)
        {
            SetCollapsedVisualState(false);
        }
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_dockSide != FloatingDockSide.None && !_pinExpanded && !_isDragging)
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed)
        {
            _collapseTimer.Stop();
            if (_isCollapsed)
            {
                SetCollapsedVisualState(false);
            }

            _isDragging = true;
            try
            {
                DragMove();
            }
            catch { }
            finally
            {
                _isDragging = false;
            }

            EvaluateSnapAfterDrag();
        }
    }

    private void EvaluateSnapAfterDrag()
    {
        var area = GetCurrentMonitorBoundsDip();

        if (Left <= area.Left + SnapThresholdDip)
        {
            _dockSide = FloatingDockSide.Left;
            Left = area.Left;
        }
        else if (Left + Width >= area.Right - SnapThresholdDip)
        {
            _dockSide = FloatingDockSide.Right;
            Left = area.Right - Width;
        }
        else if (Top <= area.Top + SnapThresholdDip)
        {
            _dockSide = FloatingDockSide.Top;
            Top = area.Top;
        }
        else
        {
            _dockSide = FloatingDockSide.None;
        }

        double savedLeft = Left;
        double savedTop = Top;
        int savedEdge = (int)_dockSide;

        _store.UpdateSettings(s =>
        {
            s.FloatingLeft = savedLeft;
            s.FloatingTop = savedTop;
            s.FloatingDockEdge = savedEdge;
        });

        if (_dockSide != FloatingDockSide.None && !_pinExpanded && !IsMouseOver)
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _showMainCallback();
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e) => _showMainCallback();

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => _toggleThemeCallback();

    private void TogglePinExpanded_Click(object sender, RoutedEventArgs e)
    {
        _pinExpanded = PinExpandedMenuItem.IsChecked;
        _store.UpdateSettings(s => s.FloatingPinExpanded = _pinExpanded);
        if (_pinExpanded)
            SetCollapsedVisualState(false);
        else if (_dockSide != FloatingDockSide.None && !IsMouseOver)
            SetCollapsedVisualState(true);
    }

    private void HideWidget_Click(object sender, RoutedEventArgs e)
    {
        _store.UpdateSettings(s => s.ShowFloatingWidget = false);
        Hide();
    }
}
