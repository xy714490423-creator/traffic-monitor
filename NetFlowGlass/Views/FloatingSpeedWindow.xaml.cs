using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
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
            if (_isDraggingActive || _isPointerDown || !CapsuleRoot.IsMouseOver)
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
            if (!_isDraggingActive &&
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
        _shellOpacity = Math.Clamp(s.FloatingOpacity, 0.15, 1.0);

        SyncFoldModeMenuChecks();
        SyncOpacityControls(_shellOpacity);
        ApplyCapsuleTheme(ThemeManager.CurrentIsDark);
        UpdateCapsuleGeometry(CapsuleRoot.Width, CapsuleRoot.Height);

        WindowStartupLocation = WindowStartupLocation.Manual;
        if (s.FloatingLeft >= -60 && s.FloatingTop >= -60 &&
            s.FloatingLeft < SystemParameters.VirtualScreenWidth - 20 &&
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
            EnsureToolWindowStealthApplied();
            ApplyDockAlignmentLayout();
            SetCapsuleStage(GetRestingStageForCurrentMode(), animate: false, useSpring: false);
            AlignWindowToDockedEdge();
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                EnsureToolWindowStealthApplied();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        EnsureToolWindowStealthApplied();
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

        double unlit = _isDarkTheme ? 0.18 : 0.22;
        for (int i = 0; i < 5; i++)
        {
            double upOp = FormatUtils.ComputeGaugeTickOpacity(upBps, i, unlit);
            double downOp = FormatUtils.ComputeGaugeTickOpacity(downBps, i, unlit);
            _sideUpTicks[i].Opacity = upOp;
            _topUpTicks[i].Opacity = upOp;
            _sideDownTicks[i].Opacity = downOp;
            _topDownTicks[i].Opacity = downOp;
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
                CapsuleRoot.Margin = new Thickness(12, 10, 12, 10);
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

    private void SetCapsuleStage(FloatingCapsuleStage stage, bool animate = true, bool useSpring = false)
    {
        if (!_isDraggingActive && (_dockSide == FloatingDockSide.None || _pinExpanded))
        {
            stage = FloatingCapsuleStage.ExpandedLarge;
        }

        FloatingCapsuleStage previousStage = _currentStage;
        _currentStage = stage;

        if (!_isDraggingActive)
        {
            ApplyDockAlignmentLayout();
            AlignWindowToDockedEdge();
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
        double curL = Left;
        double curT = Top;
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);
        Left = curL;
        Top = curT;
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

    private (double TargetLeft, double TargetTop) ComputeDockedWindowPosition(FloatingDockSide side, Rect area)
    {
        return side switch
        {
            FloatingDockSide.Left => (
                area.Left,
                Math.Clamp(Top, area.Top - 8, Math.Max(area.Top - 8, area.Bottom - CanvasHeight + 8))),
            FloatingDockSide.Right => (
                area.Right - CanvasWidth,
                Math.Clamp(Top, area.Top - 8, Math.Max(area.Top - 8, area.Bottom - CanvasHeight + 8))),
            FloatingDockSide.Top => (
                Math.Clamp(Left, area.Left - 8, Math.Max(area.Left - 8, area.Right - CanvasWidth + 8)),
                area.Top),
            _ => (Left, Top),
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

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation
        {
            To = targetLeft,
            Duration = MagneticSnapDuration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        animX.Completed += (_, _) =>
        {
            BeginAnimation(LeftProperty, null);
            Left = targetLeft;
        };

        var animY = new DoubleAnimation
        {
            To = targetTop,
            Duration = MagneticSnapDuration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        animY.Completed += (_, _) =>
        {
            BeginAnimation(TopProperty, null);
            Top = targetTop;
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

        double savedLeft;
        double savedTop;

        if (_dockSide != FloatingDockSide.None)
        {
            // Compensate internal alignment shift inside the 252×120 window first so the magnetic glide starts seamlessly
            var (newOffX, newOffY) = GetCapsuleOffsetInsideWindow(_dockSide, capW, capH);
            Left = capsuleScreenLeft - newOffX;
            Top = capsuleScreenTop - newOffY;

            var (dockedLeft, dockedTop) = ComputeDockedWindowPosition(_dockSide, area);
            savedLeft = dockedLeft;
            savedTop = dockedTop;
            AlignWindowToDockedEdge(area, animateSnap: true);
        }
        else
        {
            var (newOffX, newOffY) = GetCapsuleOffsetInsideWindow(FloatingDockSide.None, capW, capH);
            Left = capsuleScreenLeft - newOffX;
            Top = capsuleScreenTop - newOffY;
            savedLeft = Left;
            savedTop = Top;
        }

        int savedEdge = (int)_dockSide;
        _store.UpdateSettings(s =>
        {
            s.FloatingLeft = savedLeft;
            s.FloatingTop = savedTop;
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
                // After magnetic snap finishes while cursor rests on edge, settle smoothly into Stage 2 vertical capsule
                _collapseTimer.Stop();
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
