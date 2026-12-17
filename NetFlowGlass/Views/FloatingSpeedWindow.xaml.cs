using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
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
    private const double CanvasWidth = 252.0;
    private const double CanvasHeight = 120.0;

    private const double ExpandedCapsuleWidth = 228.0;
    private const double ExpandedCapsuleHeight = 56.0;

    // Upright vertical standing capsule when docked on Left / Right screen edge!
    private const double CollapsedSideWidth = 46.0;
    private const double CollapsedSideHeight = 98.0;

    // Compact horizontal capsule when docked on Top screen edge
    private const double CollapsedTopWidth = 148.0;
    private const double CollapsedTopHeight = 36.0;

    private const double EdgeGapDip = 3.0;
    private const double SnapThresholdDip = 22.0;
    private static readonly Duration AnimDuration = new(TimeSpan.FromMilliseconds(260));

    private readonly ConfigAndHistoryStore _store;
    private readonly Action _showMainCallback;
    private readonly Action _toggleThemeCallback;
    private readonly DispatcherTimer _collapseTimer;
    private readonly DispatcherTimer _opacitySaveTimer;

    private FloatingDockSide _dockSide;
    private bool _pinExpanded;
    private bool _isCollapsed;
    private bool _isDragging;
    private bool _isSyncingSlider;
    private double _shellOpacity = 0.88;
    private bool _opacityDirty;

    public FloatingSpeedWindow(ConfigAndHistoryStore store, Action showMainCallback, Action toggleThemeCallback)
    {
        InitializeComponent();
        _store = store;
        _showMainCallback = showMainCallback;
        _toggleThemeCallback = toggleThemeCallback;

        _collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(360) };
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!_isDragging &&
                !CapsuleRoot.IsMouseOver &&
                !(CapsuleContextMenu?.IsOpen ?? false) &&
                _dockSide != FloatingDockSide.None &&
                !_pinExpanded)
            {
                SetCollapsedVisualState(true, animate: true);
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
        _pinExpanded = s.FloatingPinExpanded;
        _shellOpacity = Math.Clamp(s.FloatingOpacity, 0.15, 1.0);

        PinExpandedMenuItem.IsChecked = _pinExpanded;
        SyncOpacityControls(_shellOpacity);
        ApplyCapsuleTheme(ThemeManager.CurrentIsDark);
        UpdateCapsuleGeometry(CapsuleRoot.Width, CapsuleRoot.Height);

        WindowStartupLocation = WindowStartupLocation.Manual;
        if (s.FloatingLeft >= -40 && s.FloatingTop >= -40 &&
            s.FloatingLeft < SystemParameters.VirtualScreenWidth - 30 &&
            s.FloatingTop < SystemParameters.VirtualScreenHeight - 20)
        {
            Left = s.FloatingLeft;
            Top = s.FloatingTop;
        }
        else
        {
            Left = SystemParameters.WorkArea.Right - CanvasWidth - 12;
            Top = SystemParameters.WorkArea.Bottom - CanvasHeight - 18;
            _dockSide = FloatingDockSide.None;
        }

        Loaded += (_, _) =>
        {
            ApplyDockAlignmentLayout();
            if (_dockSide != FloatingDockSide.None && !_pinExpanded)
            {
                SetCollapsedVisualState(true, animate: false);
            }
            else
            {
                SetCollapsedVisualState(false, animate: false);
                AlignWindowToDockedEdge();
            }
        };
    }

    /// <summary>
    /// Renders authentic 3D two-piece capsule gradients for BOTH Horizontal (Expanded)
    /// and Upright Vertical (Left/Right Edge Docked) orientations.
    /// </summary>
    public void ApplyCapsuleTheme(bool isDark)
    {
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
            VertWaistRingBorder.BorderBrush = MakeBrush("#22FFFFFF");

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
                (0.00, "#52FFFFFF"),
                (0.50, "#28FFFFFF"),
                (1.00, "#1A94A3B8"));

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

    public void ForceVisualModeForPreview(FloatingDockSide side, bool collapsed, double? previewOpacity = null)
    {
        _dockSide = side;
        if (previewOpacity.HasValue)
        {
            SetCapsuleOpacity(previewOpacity.Value, persist: false);
        }
        ApplyDockAlignmentLayout();
        SetCollapsedVisualState(collapsed, animate: false);
    }

    private void CapsuleRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCapsuleGeometry(e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdateCapsuleGeometry(double w, double h)
    {
        if (w <= 2 || h <= 2) return;
        // True 180-degree semicircular capsule ends for BOTH Vertical (h > w -> r = w/2)
        // and Horizontal (w > h -> r = h/2) capsule orientations!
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
                CapsuleRoot.Margin = new Thickness(12, 10, 12, 10);
                break;
        }
    }

    private (double OffsetX, double OffsetY) GetCapsuleOffsetInsideWindow(FloatingDockSide side, double capW, double capH)
    {
        return side switch
        {
            FloatingDockSide.Left => (EdgeGapDip, (CanvasHeight - capH) / 2.0),
            FloatingDockSide.Right => (CanvasWidth - EdgeGapDip - capW, (CanvasHeight - capH) / 2.0),
            FloatingDockSide.Top => ((CanvasWidth - capW) / 2.0, EdgeGapDip),
            _ => ((CanvasWidth - capW) / 2.0, (CanvasHeight - capH) / 2.0),
        };
    }

    private void SetCollapsedVisualState(bool collapse, bool animate = true)
    {
        if (_dockSide == FloatingDockSide.None || _pinExpanded)
            collapse = false;

        _isCollapsed = collapse;
        ApplyDockAlignmentLayout();
        AlignWindowToDockedEdge();

        bool isTopDock = _dockSide == FloatingDockSide.Top;
        double targetW = !collapse
            ? ExpandedCapsuleWidth
            : (isTopDock ? CollapsedTopWidth : CollapsedSideWidth);
        double targetH = !collapse
            ? ExpandedCapsuleHeight
            : (isTopDock ? CollapsedTopHeight : CollapsedSideHeight);

        double targetHorizShellOpacity = collapse ? 0.0 : 1.0;
        double targetVertShellOpacity = (collapse && !isTopDock) ? 1.0 : 0.0;
        double targetTopShellOpacity = (collapse && isTopDock) ? 1.0 : 0.0;

        double targetExpandedOpacity = collapse ? 0.0 : 1.0;
        double targetSideOpacity = (collapse && !isTopDock) ? 1.0 : 0.0;
        double targetTopOpacity = (collapse && isTopDock) ? 1.0 : 0.0;
        double slideTargetX = collapse
            ? (_dockSide == FloatingDockSide.Right ? 16.0 : (_dockSide == FloatingDockSide.Left ? -16.0 : 0.0))
            : 0.0;

        ExpandedPanel.IsHitTestVisible = !collapse;
        CollapsedSidePanel.IsHitTestVisible = collapse && !isTopDock;
        CollapsedTopPanel.IsHitTestVisible = collapse && isTopDock;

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
            ExpandedSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);

            CapsuleRoot.Width = targetW;
            CapsuleRoot.Height = targetH;
            HorizontalShellGroup.Opacity = targetHorizShellOpacity;
            VerticalShellGroup.Opacity = targetVertShellOpacity;
            TopCollapsedShellGroup.Opacity = targetTopShellOpacity;
            ExpandedPanel.Opacity = targetExpandedOpacity;
            CollapsedSidePanel.Opacity = targetSideOpacity;
            CollapsedTopPanel.Opacity = targetTopOpacity;
            ExpandedSlideTransform.X = slideTargetX;
            UpdateCapsuleGeometry(targetW, targetH);
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        AnimateDouble(CapsuleRoot, WidthProperty, targetW, ease);
        AnimateDouble(CapsuleRoot, HeightProperty, targetH, ease);
        AnimateDouble(HorizontalShellGroup, OpacityProperty, targetHorizShellOpacity, ease);
        AnimateDouble(VerticalShellGroup, OpacityProperty, targetVertShellOpacity, ease);
        AnimateDouble(TopCollapsedShellGroup, OpacityProperty, targetTopShellOpacity, ease);
        AnimateDouble(ExpandedPanel, OpacityProperty, targetExpandedOpacity, ease);
        AnimateDouble(CollapsedSidePanel, OpacityProperty, targetSideOpacity, ease);
        AnimateDouble(CollapsedTopPanel, OpacityProperty, targetTopOpacity, ease);
        AnimateDouble(ExpandedSlideTransform, TranslateTransform.XProperty, slideTargetX, ease);
    }

    private static void AnimateDouble(IAnimatable target, DependencyProperty prop, double toValue, IEasingFunction ease)
    {
        var anim = new DoubleAnimation
        {
            To = toValue,
            Duration = AnimDuration,
            EasingFunction = ease,
        };
        target.BeginAnimation(prop, anim);
    }

    private Rect GetCurrentMonitorBoundsDip()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            int pxCenterX = (int)Math.Round((Left + CanvasWidth / 2.0) * scaleX);
            int pxCenterY = (int)Math.Round((Top + CanvasHeight / 2.0) * scaleY);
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

    private void AlignWindowToDockedEdge(Rect? precomputedArea = null)
    {
        if (_dockSide == FloatingDockSide.None) return;
        var area = precomputedArea ?? GetCurrentMonitorBoundsDip();

        switch (_dockSide)
        {
            case FloatingDockSide.Left:
                Left = area.Left;
                Top = Math.Clamp(Top, area.Top - 8, Math.Max(area.Top - 8, area.Bottom - CanvasHeight + 8));
                break;

            case FloatingDockSide.Right:
                Left = area.Right - CanvasWidth;
                Top = Math.Clamp(Top, area.Top - 8, Math.Max(area.Top - 8, area.Bottom - CanvasHeight + 8));
                break;

            case FloatingDockSide.Top:
                Top = area.Top;
                Left = Math.Clamp(Left, area.Left - 8, Math.Max(area.Left - 8, area.Right - CanvasWidth + 8));
                break;
        }
    }

    private void CapsuleRoot_MouseEnter(object sender, MouseEventArgs e)
    {
        _collapseTimer.Stop();
        if (_isCollapsed)
        {
            SetCollapsedVisualState(false, animate: true);
        }
    }

    private void CapsuleRoot_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_dockSide != FloatingDockSide.None &&
            !_pinExpanded &&
            !_isDragging &&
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
            _showMainCallback();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed)
        {
            _collapseTimer.Stop();
            if (_isCollapsed)
            {
                SetCollapsedVisualState(false, animate: false);
            }

            double beforeLeft = Left;
            double beforeTop = Top;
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

            if (Math.Abs(Left - beforeLeft) > 0.5 || Math.Abs(Top - beforeTop) > 0.5)
            {
                EvaluateSnapAfterDrag();
            }
        }
    }

    private void EvaluateSnapAfterDrag()
    {
        var area = GetCurrentMonitorBoundsDip();
        double capW = CapsuleRoot.ActualWidth > 10 ? CapsuleRoot.ActualWidth : ExpandedCapsuleWidth;
        double capH = CapsuleRoot.ActualHeight > 10 ? CapsuleRoot.ActualHeight : ExpandedCapsuleHeight;

        var (oldOffX, oldOffY) = GetCapsuleOffsetInsideWindow(_dockSide, capW, capH);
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

        if (_dockSide != FloatingDockSide.None)
        {
            AlignWindowToDockedEdge(area);
        }
        else
        {
            var (newOffX, newOffY) = GetCapsuleOffsetInsideWindow(FloatingDockSide.None, capW, capH);
            Left = capsuleScreenLeft - newOffX;
            Top = capsuleScreenTop - newOffY;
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

        if (_dockSide != FloatingDockSide.None && !_pinExpanded && !CapsuleRoot.IsMouseOver)
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private void CapsuleContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _collapseTimer.Stop();
        SyncOpacityControls(_shellOpacity);
        if (_isCollapsed)
        {
            SetCollapsedVisualState(false, animate: true);
        }
    }

    private void CapsuleContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        FlushOpacitySettingIfDirty();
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

    private void OpenMain_Click(object sender, RoutedEventArgs e) => _showMainCallback();

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => _toggleThemeCallback();

    private void TogglePinExpanded_Click(object sender, RoutedEventArgs e)
    {
        _pinExpanded = PinExpandedMenuItem.IsChecked;
        _store.UpdateSettings(s => s.FloatingPinExpanded = _pinExpanded);
        if (_pinExpanded)
        {
            SetCollapsedVisualState(false, animate: true);
        }
        else if (_dockSide != FloatingDockSide.None && !CapsuleRoot.IsMouseOver)
        {
            SetCollapsedVisualState(true, animate: true);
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
