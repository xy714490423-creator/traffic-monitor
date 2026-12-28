using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;
using NetFlowGlass.ViewModels;
using NetFlowGlass.Views;

namespace NetFlowGlass;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush CalendarEndpointForeground = CreateFrozenBrush(Color.FromRgb(17, 24, 39));

    private readonly ConfigAndHistoryStore _store;
    private readonly ProcessMetadataCache _metaCache;
    private readonly TrafficEngine _engine;

    private readonly ObservableCollection<RealtimeRowViewModel> _realtimeRows = new();
    private readonly Dictionary<string, RealtimeRowViewModel> _realtimeMap = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<RealtimeAppSnapshot> _latestSnapshots = Array.Empty<RealtimeAppSnapshot>();

    // Engine tick coalescing & idle-skip state
    private sealed record CoalescedTick(RealtimeTickEventArgs Args, long GuaranteedRulesSeq);
    private CoalescedTick? _pendingTick;
    private int _tickDispatchQueued;
    private CoalescedTick? _lastAppliedTick;
    private bool _realtimeUiDirtyWhileHidden;
    private string _lastTrayTooltip = "";
    private string _lastEngineDotBrushKey = "";
    private long _rulesChangedSeq;
    private long _lastTickReceivedRulesSeq;
    private long _latestSnapshotsRulesSeq;

    // Realtime filter & sort state
    private bool _isHistoryTab;
    private AppCategory? _rtCategoryFilter;
    private string _rtSortColumn = "Up";
    private bool _rtSortDesc = true;

    // History filter, sort, debounce & dual-calendar state
    private List<HistoryRowViewModel> _historyRows = new();
    private AppCategory? _histCategoryFilter;
    private string _histSortColumn = "Up";
    private bool _histSortDesc = true;
    private DateOnly? _histStartDate;
    private DateOnly? _histEndDate;
    private bool _histUserPickedCustomRange;
    private readonly DispatcherTimer _searchDebounceTimer;
    private long _historyQueryVersion;
    private CancellationTokenSource? _historyLoadCts;
    private bool _isClearingHistory;

    // Temporary calendar popup selection state
    private DateOnly _calRightMonth;
    private DateOnly? _tempStartDate;
    private DateOnly? _tempEndDate;
    private bool _awaitingSecondClick;

    // Async AutoStart cache & serialization (zero synchronous schtasks.exe on UI thread)
    private bool _cachedAutoStartEnabled;
    private bool _isTogglingAutoStart;
    private bool _initialAutoStartResolved;
    private Task<bool>? _initialAutoStartTask;
    private int _autoStartMutationVersion;

    // Tray & child windows
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ContextMenuStrip? _trayMenu;
    private System.Drawing.Icon? _customTrayIcon;
    private FloatingSpeedWindow? _floatingWindow;
    private AllConnectionsWindow? _connectionsWindow;
    private SpeedLimitListWindow? _speedLimitWindow;
    private UpdateDialog? _updateDialog;
    private bool _isMandatoryModalOpen;
    private UpdateCheckResult? _deferredMandatoryUpdate;
    private bool _restoreConnectionsOnShow;
    private bool _restoreSpeedLimitOnShow;
    private bool _restoreUpdateDialogOnShow;
    private WindowState _lastWindowState = WindowState.Normal;
    private bool _isRestoringFromTray;
    private UpdateCheckResult? _cachedUpdateResult;
    private volatile bool _allowRealExit;
    private volatile bool _isExiting;
    private int _cleanedUp;

    public MainWindow(
        ConfigAndHistoryStore store,
        ProcessMetadataCache metaCache,
        TrafficEngine engine,
        bool startMinimized)
    {
        InitializeComponent();

        _store = store;
        _metaCache = metaCache;
        _engine = engine;

        var today = DateOnly.FromDateTime(DateTime.Now);
        _histStartDate = today;
        _histEndDate = today;
        _calRightMonth = new DateOnly(today.Year, today.Month, 1);

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            if (_isExiting) return;
            if (_isHistoryTab)
                _ = RefreshHistoryViewAsync();
            else
                ApplyRealtimeSnapshotsToCollection();
        };

        RealtimeItemsControl.ItemsSource = _realtimeRows;

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        Closing += MainWindow_Closing;
        StateChanged += (_, _) =>
        {
            var prevState = _lastWindowState;
            _lastWindowState = WindowState;

            if (WindowState != WindowState.Minimized && IsVisible)
            {
                FlushPendingTickUiIfNeeded();
                if (!_isRestoringFromTray && prevState == WindowState.Minimized && _isHistoryTab)
                {
                    _ = RefreshHistoryViewAsync();
                }
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                FlushPendingTickUiIfNeeded();
            }
        };

        InitializeSystemTray();
        UpdateCheckBtn.Content = $"{UpdateService.CurrentDisplayVersion} 更新";
        SyncTopBarButtons();
        UpdateDateRangeButtonLabel();

        _store.RulesChanged += OnStoreRulesChanged;
        _store.SettingsChanged += OnStoreSettingsChanged;
        _engine.TickUpdated += OnEngineTickReceived;

        UpdateRulesButtonCount();

        if (_store.GetSettings().ShowFloatingWidget)
        {
            EnsureFloatingWidgetVisible(true);
        }

        if (startMinimized)
        {
            Hide();
        }

        _initialAutoStartTask = InitializeAutoStartAsync();
        _ = CheckUpdateSilentlyOnStartupAsync();
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Geometry CreateBottomRoundedClip(double width, double height, double radius = 7.0)
    {
        double r = Math.Min(radius, Math.Min(width / 2.0, height / 2.0));
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(width, 0), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(width, height - r), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new Point(width - r, height), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
            ctx.LineTo(new Point(r, height), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new Point(0, height - r), new Size(r, r), 0, false, SweepDirection.Clockwise, false, false);
        }
        geom.Freeze();
        return geom;
    }

    private void ListClipHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            fe.Clip = CreateBottomRoundedClip(e.NewSize.Width, e.NewSize.Height, radius: 7.0);
        }
    }

    // =========================================================================
    // Store Event Handlers
    // =========================================================================
    private void OnStoreRulesChanged()
    {
        if (_isExiting) return;
        Interlocked.Increment(ref _rulesChangedSeq);
        Dispatcher.InvokeAsync(() =>
        {
            if (_isExiting) return;
            UpdateRulesButtonCount();

            // Refresh Realtime row limit badges immediately without waiting for the next 1s engine tick
            foreach (var vm in _realtimeRows)
            {
                vm.ApplyRuleBadge(_store.FindMatchingRule(vm.ExeName, vm.ExePath));
            }

            // Update History row limit badges in-place so History scroll position is preserved
            if (_isHistoryTab)
            {
                foreach (var vm in _historyRows)
                {
                    vm.ApplyRuleBadge(_store.FindMatchingRule(vm.ExeName, vm.ExePath));
                }
            }
        });
    }

    private void OnStoreSettingsChanged()
    {
        if (_isExiting) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isExiting) SyncTopBarButtons();
        });
    }

    // =========================================================================
    // Startup Async AutoStart & Mandatory/Optional OTA Update Orchestration
    // =========================================================================
    private async Task<bool> InitializeAutoStartAsync()
    {
        int startVer = Volatile.Read(ref _autoStartMutationVersion);
        try
        {
            bool enabled = await Task.Run(() =>
            {
                StartupTaskHelper.UpgradeLegacyScheduledTaskIfNeeded();
                return StartupTaskHelper.IsAutoStartEnabled();
            }).ConfigureAwait(false);

            if (_isExiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return enabled;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_isExiting) return;
                _initialAutoStartResolved = true;
                if (!_isTogglingAutoStart && Volatile.Read(ref _autoStartMutationVersion) == startVer)
                {
                    _cachedAutoStartEnabled = enabled;
                    SyncTopBarButtons();
                }
            });
            return enabled;
        }
        catch
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!_isExiting) _initialAutoStartResolved = true;
                    });
                }
                catch { }
            }
            return _cachedAutoStartEnabled;
        }
    }

    private async Task CheckUpdateSilentlyOnStartupAsync()
    {
        try
        {
            await Task.Delay(3000);
            if (_isExiting || _allowRealExit) return;

            var res = await UpdateService.CheckForUpdateAsync();
            if (_isExiting || _allowRealExit) return;
            if (!res.Success || !res.HasUpdate || res.Manifest == null) return;

            _cachedUpdateResult = res;
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isExiting || _allowRealExit) return;

                string disp = string.IsNullOrWhiteSpace(res.Manifest.DisplayVersion)
                    ? $"v{res.Manifest.Version}"
                    : res.Manifest.DisplayVersion;
                UpdateCheckBtn.Content = $"⬆ 新版 {disp}";

                if (res.IsMandatoryUpdate)
                {
                    // Mandatory force-update: surface even if started --minimized in tray
                    OpenMandatoryUpdateDialog(res);
                }
                else if (IsVisible && WindowState != WindowState.Minimized && _updateDialog == null)
                {
                    OpenUpdateDialog(res);
                }
            });
        }
        catch { }
    }

    private void UpdateCheckBtn_Click(object sender, RoutedEventArgs e) => OpenUpdateDialog(_cachedUpdateResult);

    private void OnMandatoryUpdateDiscoveredFromModelessDialog(UpdateCheckResult res)
    {
        if (_isExiting) return;
        _cachedUpdateResult = res;

        Dispatcher.InvokeAsync(() =>
        {
            if (_isExiting) return;
            if (res.Manifest != null)
            {
                string disp = string.IsNullOrWhiteSpace(res.Manifest.DisplayVersion)
                    ? $"v{res.Manifest.Version}"
                    : res.Manifest.DisplayVersion;
                UpdateCheckBtn.Content = $"⬆ 新版 {disp}";
            }
            OpenMandatoryUpdateDialog(res);
        });
    }

    private void OnModelessUpdateDownloadEndedWithoutExit()
    {
        if (_isExiting) return;

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.InvokeAsync(OnModelessUpdateDownloadEndedWithoutExit);
            }
            return;
        }

        if (_isMandatoryModalOpen || _deferredMandatoryUpdate == null) return;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

        var pending = _deferredMandatoryUpdate;
        _deferredMandatoryUpdate = null;
        _ = Dispatcher.InvokeAsync(() => OpenMandatoryUpdateDialog(pending));
    }

    private void OpenMandatoryUpdateDialog(UpdateCheckResult res)
    {
        if (_isExiting) return;

        _cachedUpdateResult = res;

        if (_isMandatoryModalOpen)
        {
            if (_updateDialog != null)
                RestoreAndActivateChildWindow(_updateDialog);
            return;
        }

        if (_updateDialog != null)
        {
            if (_updateDialog.IsDownloading)
            {
                _deferredMandatoryUpdate = res;
                return;
            }

            _deferredMandatoryUpdate = null;
            try
            {
                _updateDialog.AllowCloseForReplacement();
                _updateDialog.Close();
            }
            catch { }

            if (_updateDialog != null)
            {
                _deferredMandatoryUpdate = res;
                return;
            }
        }

        _deferredMandatoryUpdate = null;
        _restoreUpdateDialogOnShow = false;
        _isMandatoryModalOpen = true;
        try
        {
            BringToFrontFromTray();
            if (_isExiting) return;

            var mandatoryDlg = new UpdateDialog(ExitApplicationCompletely, res, isMandatory: true)
            {
                Owner = IsVisible ? this : null
            };
            _updateDialog = mandatoryDlg;
            mandatoryDlg.Closed += (_, _) =>
            {
                if (ReferenceEquals(_updateDialog, mandatoryDlg))
                {
                    _updateDialog = null;
                    _restoreUpdateDialogOnShow = false;
                }
            };

            mandatoryDlg.ShowDialog();
        }
        finally
        {
            _isMandatoryModalOpen = false;
        }

        // If closed without launching the updater (which sets _isExiting via ExitApplicationCompletely), enforce exit
        if (!_isExiting)
        {
            ExitApplicationCompletely();
        }
    }

    private void OpenUpdateDialog(UpdateCheckResult? preloaded = null)
    {
        if (_isExiting) return;

        if (_isMandatoryModalOpen)
        {
            if (_updateDialog != null)
                RestoreAndActivateChildWindow(_updateDialog);
            return;
        }

        if (preloaded?.IsMandatoryUpdate == true)
        {
            OpenMandatoryUpdateDialog(preloaded);
            return;
        }

        if (preloaded == null && _cachedUpdateResult?.IsMandatoryUpdate == true)
        {
            OpenMandatoryUpdateDialog(_cachedUpdateResult);
            return;
        }

        if (_updateDialog != null)
        {
            _restoreUpdateDialogOnShow = false;
            if (_updateDialog.Owner == null && IsVisible)
            {
                try { _updateDialog.Owner = this; } catch { }
            }
            RestoreAndActivateChildWindow(_updateDialog);
            return;
        }

        var dlg = new UpdateDialog(
            ExitApplicationCompletely,
            preloaded,
            isMandatory: false,
            onMandatoryDiscovered: OnMandatoryUpdateDiscoveredFromModelessDialog,
            onDownloadEndedWithoutExit: OnModelessUpdateDownloadEndedWithoutExit)
        {
            Owner = IsVisible ? this : null
        };
        _updateDialog = dlg;
        dlg.Closed += (_, _) =>
        {
            if (ReferenceEquals(_updateDialog, dlg))
            {
                _updateDialog = null;
                _restoreUpdateDialogOnShow = false;
            }

            if (!_isExiting && !_isMandatoryModalOpen && _deferredMandatoryUpdate != null)
            {
                var pendingMandatory = _deferredMandatoryUpdate;
                _deferredMandatoryUpdate = null;
                Dispatcher.InvokeAsync(() => OpenMandatoryUpdateDialog(pendingMandatory));
            }
        };
        dlg.Show();
    }

    // =========================================================================
    // System Tray, Owned Window Lifecycle & Clean Shutdown
    // =========================================================================
    private void InitializeSystemTray()
    {
        try
        {
            System.Drawing.Icon? ico = null;
            string icoFile = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoFile))
            {
                ico = new System.Drawing.Icon(icoFile);
            }
            else if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                ico = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }
            _customTrayIcon = ico;

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("打开流量监控", null, (_, _) => Dispatcher.InvokeAsync(BringToFrontFromTray));
            menu.Items.Add("显示 / 隐藏网速悬浮窗", null, (_, _) => Dispatcher.InvokeAsync(ToggleFloatingWidget));
            menu.Items.Add("切换白天 / 夜晚毛玻璃", null, (_, _) => Dispatcher.InvokeAsync(ToggleDayNightTheme));
            menu.Items.Add("启用 / 暂停内核限速引擎", null, (_, _) => Dispatcher.InvokeAsync(ToggleOrElevateEngine));
            menu.Items.Add("检查在线更新...", null, (_, _) => Dispatcher.InvokeAsync(() =>
            {
                if (_isExiting) return;
                BringToFrontFromTray();
                OpenUpdateDialog(_cachedUpdateResult);
            }));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("彻底退出程序", null, (_, _) => Dispatcher.InvokeAsync(ExitApplicationCompletely));
            _trayMenu = menu;

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = _customTrayIcon ?? System.Drawing.SystemIcons.Shield,
                Text = "流量监控",
                Visible = true,
                ContextMenuStrip = _trayMenu,
            };
            _lastTrayTooltip = "流量监控";
            _trayIcon.MouseClick += (_, ev) =>
            {
                if (ev.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    Dispatcher.InvokeAsync(BringToFrontFromTray);
                }
            };
        }
        catch
        {
            // Ignore tray init errors in restricted sessions
        }
    }

    private static void RestoreAndActivateChildWindow(Window win)
    {
        if (!win.IsVisible) win.Show();
        if (win.WindowState == WindowState.Minimized)
            win.WindowState = WindowState.Normal;
        win.Activate();
    }

    private void HideToTray()
    {
        if (_connectionsWindow != null && _connectionsWindow.IsLoaded && _connectionsWindow.IsVisible)
        {
            _restoreConnectionsOnShow = true;
            _connectionsWindow.Hide();
        }

        if (_speedLimitWindow != null && _speedLimitWindow.IsLoaded && _speedLimitWindow.IsVisible)
        {
            _restoreSpeedLimitOnShow = true;
            _speedLimitWindow.Hide();
        }

        if (_updateDialog != null && _updateDialog.IsLoaded && _updateDialog.IsVisible)
        {
            bool keepUpdateDialogVisible = _updateDialog.IsDownloading || _updateDialog.IsMandatory;

            if (keepUpdateDialogVisible)
            {
                if (ReferenceEquals(_updateDialog.Owner, this))
                {
                    _updateDialog.Owner = null;
                }
                _restoreUpdateDialogOnShow = false;
            }
            else
            {
                _restoreUpdateDialogOnShow = true;
                _updateDialog.Hide();
            }
        }

        Hide();
    }

    public void BringToFrontFromTray()
    {
        if (_isExiting) return;

        _isRestoringFromTray = true;
        try
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }
        finally
        {
            _isRestoringFromTray = false;
        }

        if (_restoreConnectionsOnShow && _connectionsWindow != null && _connectionsWindow.IsLoaded)
        {
            _restoreConnectionsOnShow = false;
            RestoreAndActivateChildWindow(_connectionsWindow);
        }

        if (_restoreSpeedLimitOnShow && _speedLimitWindow != null && _speedLimitWindow.IsLoaded)
        {
            _restoreSpeedLimitOnShow = false;
            RestoreAndActivateChildWindow(_speedLimitWindow);
        }

        if (_updateDialog != null && _updateDialog.IsLoaded)
        {
            if (_restoreUpdateDialogOnShow)
            {
                _restoreUpdateDialogOnShow = false;
                if (_updateDialog.Owner == null && IsVisible)
                {
                    try { _updateDialog.Owner = this; } catch { }
                }
                RestoreAndActivateChildWindow(_updateDialog);
            }
            else if (_updateDialog.IsVisible)
            {
                if (_updateDialog.Owner == null && IsVisible)
                {
                    try { _updateDialog.Owner = this; } catch { }
                }
                RestoreAndActivateChildWindow(_updateDialog);
            }
        }

        FlushPendingTickUiIfNeeded();
        if (_isHistoryTab)
        {
            _ = RefreshHistoryViewAsync();
        }

        if (!_isExiting &&
            _deferredMandatoryUpdate != null &&
            !_isMandatoryModalOpen &&
            (_updateDialog == null || !_updateDialog.IsDownloading) &&
            !Dispatcher.HasShutdownStarted &&
            !Dispatcher.HasShutdownFinished)
        {
            var pending = _deferredMandatoryUpdate;
            _deferredMandatoryUpdate = null;
            _ = Dispatcher.InvokeAsync(() => OpenMandatoryUpdateDialog(pending));
        }
    }

    public void CleanupForExit()
    {
        _isExiting = true;
        _allowRealExit = true;

        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
            return;

        _store.RulesChanged -= OnStoreRulesChanged;
        _store.SettingsChanged -= OnStoreSettingsChanged;
        _engine.TickUpdated -= OnEngineTickReceived;

        _searchDebounceTimer.Stop();
        var histCts = Interlocked.Exchange(ref _historyLoadCts, null);
        try { histCts?.Cancel(); } catch { }

        try { _floatingWindow?.CloseForShutdown(); } catch { }
        _floatingWindow = null;

        try { _connectionsWindow?.Close(); } catch { }
        _connectionsWindow = null;

        try { _speedLimitWindow?.Close(); } catch { }
        _speedLimitWindow = null;

        try
        {
            _updateDialog?.AllowCloseForShutdown();
            _updateDialog?.Close();
        }
        catch { }
        _updateDialog = null;

        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.ContextMenuStrip = null;
                _trayIcon.Dispose();
            }
            catch { }
            _trayIcon = null;
        }

        if (_trayMenu != null)
        {
            try { _trayMenu.Dispose(); } catch { }
            _trayMenu = null;
        }

        if (_customTrayIcon != null)
        {
            try { _customTrayIcon.Dispose(); } catch { }
            _customTrayIcon = null;
        }

        try { _engine.Dispose(); } catch { }
    }

    public void ExitApplicationCompletely()
    {
        if (_isExiting) return;
        _isExiting = true;
        _allowRealExit = true;

        CleanupForExit();
        try
        {
            Application.Current?.Shutdown();
        }
        catch { }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isExiting)
        {
            CleanupForExit();
            return;
        }

        if (!_allowRealExit && _store.GetSettings().MinimizeToTrayOnClose && _trayIcon != null)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        ExitApplicationCompletely();
    }

    private void SyncTopBarButtons()
    {
        var s = _store.GetSettings();
        ThemeSwitchBtn.Content = s.IsDarkMode ? "🌙 夜晚" : "☀ 白天";

        if (!_engine.IsElevated)
        {
            EngineSwitchBtn.Content = "🔑 提权开启限速";
        }
        else
        {
            EngineSwitchBtn.Content = s.EngineEnabled ? "🛡 限速引擎: 开" : "🛡 限速引擎: 停";
        }

        // Zero-latency read from cached state (never blocks UI thread with schtasks.exe)
        AutoStartBtn.Content = _cachedAutoStartEnabled ? "🚀 自启: 开" : "🚀 自启: 关";
    }

    private void UpdateRulesButtonCount()
    {
        int cnt = _store.GetRulesSnapshot().Count;
        OpenSpeedLimitsBtn.Content = cnt > 0 ? $"限速程序 ({cnt})" : "限速程序";
    }

    // =========================================================================
    // 1-Second Engine Tick Update (Coalesced, Idle-Skipped, Zero-Flicker Diff)
    // =========================================================================
    private void OnEngineTickReceived(RealtimeTickEventArgs args)
    {
        if (_isExiting) return;
        long seqNow = Volatile.Read(ref _rulesChangedSeq);
        long guaranteedSeq = Interlocked.Exchange(ref _lastTickReceivedRulesSeq, seqNow);
        Interlocked.Exchange(ref _pendingTick, new CoalescedTick(args, guaranteedSeq));
        if (Interlocked.Exchange(ref _tickDispatchQueued, 1) == 0)
        {
            Dispatcher.InvokeAsync(ProcessCoalescedTick);
        }
    }

    private void ProcessCoalescedTick()
    {
        Interlocked.Exchange(ref _tickDispatchQueued, 0);
        if (_isExiting) return;

        var tick = Interlocked.Exchange(ref _pendingTick, null);
        if (tick == null) return;

        OnEngineTick(tick);

        if (!_isExiting &&
            Volatile.Read(ref _pendingTick) != null &&
            Interlocked.Exchange(ref _tickDispatchQueued, 1) == 0)
        {
            Dispatcher.InvokeAsync(ProcessCoalescedTick);
        }
    }

    private void OnEngineTick(CoalescedTick tick)
    {
        var args = tick.Args;
        _lastAppliedTick = tick;
        _latestSnapshots = args.Apps;
        _latestSnapshotsRulesSeq = tick.GuaranteedRulesSeq;

        if (_floatingWindow != null && _floatingWindow.IsVisible)
        {
            _floatingWindow.UpdateMetrics(
                args.TotalDownloadSpeed,
                args.TotalUploadSpeed,
                args.TodayTotalDownloadBytes,
                args.TodayTotalUploadBytes);
        }

        string? downStr = null;
        string? upStr = null;

        if (_trayIcon != null)
        {
            downStr = FormatUtils.FormatSpeed(args.TotalDownloadSpeed);
            upStr = FormatUtils.FormatSpeed(args.TotalUploadSpeed);
            string tip = $"流量监控 ({UpdateService.CurrentDisplayVersion})\n下载: {downStr} | 上传: {upStr}";
            if (tip.Length > 63) tip = tip[..63];
            if (!string.Equals(_lastTrayTooltip, tip, StringComparison.Ordinal))
            {
                _lastTrayTooltip = tip;
                _trayIcon.Text = tip;
            }
        }

        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _realtimeUiDirtyWhileHidden = true;
            return;
        }

        _realtimeUiDirtyWhileHidden = false;
        downStr ??= FormatUtils.FormatSpeed(args.TotalDownloadSpeed);
        upStr ??= FormatUtils.FormatSpeed(args.TotalUploadSpeed);
        ApplyTickToMainWindowUi(args, downStr, upStr);
    }

    private void FlushPendingTickUiIfNeeded()
    {
        if (_isExiting || !IsVisible || WindowState == WindowState.Minimized)
            return;

        var tick = Interlocked.Exchange(ref _pendingTick, null)
            ?? (_realtimeUiDirtyWhileHidden ? _lastAppliedTick : null);
        if (tick == null) return;

        var args = tick.Args;
        _realtimeUiDirtyWhileHidden = false;
        _lastAppliedTick = tick;
        _latestSnapshots = args.Apps;
        _latestSnapshotsRulesSeq = tick.GuaranteedRulesSeq;

        string downStr = FormatUtils.FormatSpeed(args.TotalDownloadSpeed);
        string upStr = FormatUtils.FormatSpeed(args.TotalUploadSpeed);
        ApplyTickToMainWindowUi(args, downStr, upStr);
    }

    private void ApplyTickToMainWindowUi(RealtimeTickEventArgs args, string downStr, string upStr)
    {
        TotalDownSpeedText.Text = $"↓ {downStr}";
        TotalUpSpeedText.Text = $"↑ {upStr}";
        EngineStatusFooterText.Text = args.EngineStatusText;

        string dotBrushKey;
        if (!args.IsElevated)
        {
            dotBrushKey = "UpSpeedBrush";
            EngineShortText.Text = "普通权限（仅连接查看）";
        }
        else if (args.IsKernelMonitorActive)
        {
            dotBrushKey = "SuccessBrush";
            EngineShortText.Text = args.IsShaperActive ? "监控+限速生效中" : "实时监控中";
        }
        else
        {
            dotBrushKey = "MutedTextBrush";
            EngineShortText.Text = "引擎已暂停";
        }

        if (!string.Equals(_lastEngineDotBrushKey, dotBrushKey, StringComparison.Ordinal))
        {
            _lastEngineDotBrushKey = dotBrushKey;
            EngineDot.SetResourceReference(Shape.FillProperty, dotBrushKey);
        }

        if (!_isHistoryTab)
        {
            ApplyRealtimeSnapshotsToCollection();
        }
    }

    private void ApplyRealtimeSnapshotsToCollection()
    {
        string kw = (SearchBox.Text ?? "").Trim();
        bool refreshRulesFromStore = _latestSnapshotsRulesSeq != Volatile.Read(ref _rulesChangedSeq);

        IEnumerable<RealtimeAppSnapshot> query = _latestSnapshots;
        if (_rtCategoryFilter.HasValue)
        {
            query = query.Where(s => s.Metadata.Category == _rtCategoryFilter.Value);
        }
        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(s =>
                s.Metadata.ExeName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                s.Metadata.DisplayName.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }

        query = (_rtSortColumn, _rtSortDesc) switch
        {
            ("Name", false) => query
                .OrderBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Name", true) => query
                .OrderByDescending(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Down", false) => query
                .OrderBy(s => s.DownloadSpeedBytesPerSec)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Down", true) => query
                .OrderByDescending(s => s.DownloadSpeedBytesPerSec)
                .ThenByDescending(s => s.ConnectionCount)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Up", false) => query
                .OrderBy(s => s.UploadSpeedBytesPerSec)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Up", true) => query
                .OrderByDescending(s => s.UploadSpeedBytesPerSec)
                .ThenByDescending(s => s.DownloadSpeedBytesPerSec)
                .ThenByDescending(s => s.ConnectionCount)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Conn", false) => query
                .OrderBy(s => s.ConnectionCount)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            ("Conn", true) => query
                .OrderByDescending(s => s.ConnectionCount)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
            _ => query
                .OrderByDescending(s => s.UploadSpeedBytesPerSec)
                .ThenByDescending(s => s.ConnectionCount)
                .ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Metadata.AppKey, StringComparer.OrdinalIgnoreCase),
        };

        var desired = query.ToList();
        var desiredKeys = new HashSet<string>(desired.Select(d => d.Metadata.AppKey), StringComparer.OrdinalIgnoreCase);

        // Remove rows no longer visible
        for (int i = _realtimeRows.Count - 1; i >= 0; i--)
        {
            string key = _realtimeRows[i].AppKey;
            if (!desiredKeys.Contains(key))
            {
                _realtimeRows.RemoveAt(i);
                _realtimeMap.Remove(key);
            }
        }

        // Upsert and move into exact sorted order without recreating existing ViewModels
        for (int targetIdx = 0; targetIdx < desired.Count; targetIdx++)
        {
            var snap = desired[targetIdx];
            string key = snap.Metadata.AppKey;

            if (!_realtimeMap.TryGetValue(key, out var vm))
            {
                vm = new RealtimeRowViewModel(key);
                vm.UpdateFromSnapshot(snap);
                if (refreshRulesFromStore)
                    vm.ApplyRuleBadge(_store.FindMatchingRule(vm.ExeName, vm.ExePath));
                _realtimeMap[key] = vm;
                _realtimeRows.Insert(targetIdx, vm);
            }
            else
            {
                vm.UpdateFromSnapshot(snap);
                if (refreshRulesFromStore)
                    vm.ApplyRuleBadge(_store.FindMatchingRule(vm.ExeName, vm.ExePath));
                int curIdx = _realtimeRows.IndexOf(vm);
                if (curIdx >= 0 && curIdx != targetIdx)
                {
                    _realtimeRows.Move(curIdx, targetIdx);
                }
            }
        }
    }

    // =========================================================================
    // Top-Bar & Tab Handlers
    // =========================================================================
    private void EngineSwitchBtn_Click(object sender, RoutedEventArgs e) => ToggleOrElevateEngine();

    private void ToggleOrElevateEngine()
    {
        if (_isExiting) return;
        if (!_engine.IsElevated)
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = $"--no-elevate --wait-pid {Environment.ProcessId}",
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = AppContext.BaseDirectory,
                    };
                    using var proc = Process.Start(psi);
                    if (proc == null) return;

                    (Application.Current as App)?.ReleaseSingleInstanceForRelaunch();
                    ExitApplicationCompletely();
                }
            }
            catch
            {
                GlassMessageDialog.ShowInfo(
                    IsVisible ? this : null,
                    "未授予管理员权限",
                    "加载微软签名的 WinDivert 测速与限速驱动需要管理员权限，请在系统 UAC 提示中点击「是」。");
            }
            return;
        }

        bool current = _store.GetSettings().EngineEnabled;
        _store.UpdateSettings(s => s.EngineEnabled = !current);
    }

    private async void AutoStartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isTogglingAutoStart || _isExiting) return;

        if (!_engine.IsElevated)
        {
            GlassMessageDialog.ShowInfo(
                IsVisible ? this : null,
                "需要管理员权限",
                "请先点击「🔑 提权开启限速」以管理员模式运行，即可一键配置免弹窗开机静默自启。");
            return;
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        _isTogglingAutoStart = true;
        AutoStartBtn.IsEnabled = false;
        try
        {
            if (!_initialAutoStartResolved && _initialAutoStartTask != null)
            {
                try
                {
                    _cachedAutoStartEnabled = await _initialAutoStartTask;
                }
                catch { }
                _initialAutoStartResolved = true;
            }

            if (_isExiting) return;

            Interlocked.Increment(ref _autoStartMutationVersion);
            bool target = !_cachedAutoStartEnabled;

            var (ok, msg) = await Task.Run(() =>
            {
                bool success = StartupTaskHelper.SetAutoStart(target, exePath, out string err);
                return (success, err);
            });

            bool actualState = await StartupTaskHelper.IsAutoStartEnabledAsync(forceRefresh: true);
            if (_isExiting) return;

            _cachedAutoStartEnabled = actualState;
            SyncTopBarButtons();

            if (!ok)
            {
                GlassMessageDialog.ShowInfo(IsVisible ? this : null, "设置失败", msg);
            }
            else if (IsVisible)
            {
                GlassMessageDialog.ShowInfo(this, "开机自启设置", msg);
            }
        }
        catch (Exception ex)
        {
            if (!_isExiting)
            {
                GlassMessageDialog.ShowInfo(IsVisible ? this : null, "设置失败", ex.Message);
            }
        }
        finally
        {
            _isTogglingAutoStart = false;
            if (!_isExiting)
            {
                AutoStartBtn.IsEnabled = true;
            }
        }
    }

    private void ThemeSwitchBtn_Click(object sender, RoutedEventArgs e) => ToggleDayNightTheme();

    private void ToggleDayNightTheme()
    {
        if (_isExiting) return;
        bool nextDark = !_store.GetSettings().IsDarkMode;
        _store.UpdateSettings(s => s.IsDarkMode = nextDark);
        ThemeManager.ApplyTheme(nextDark);
        if (CalendarPopup.IsOpen) RenderDualCalendar();
    }

    private void FloatingToggleBtn_Click(object sender, RoutedEventArgs e) => ToggleFloatingWidget();

    private void ToggleFloatingWidget()
    {
        if (_isExiting) return;
        bool show = !_store.GetSettings().ShowFloatingWidget;
        _store.UpdateSettings(s => s.ShowFloatingWidget = show);
        EnsureFloatingWidgetVisible(show);
    }

    private void EnsureFloatingWidgetVisible(bool visible)
    {
        if (_isExiting) return;
        if (visible)
        {
            if (_floatingWindow == null)
            {
                _floatingWindow = new FloatingSpeedWindow(_store, BringToFrontFromTray, ToggleDayNightTheme);
                _floatingWindow.Closed += (_, _) => _floatingWindow = null;
            }
            if (!_floatingWindow.IsVisible)
            {
                _floatingWindow.Show();
            }
            if (_lastAppliedTick != null)
            {
                var args = _lastAppliedTick.Args;
                _floatingWindow.UpdateMetrics(
                    args.TotalDownloadSpeed,
                    args.TotalUploadSpeed,
                    args.TodayTotalDownloadBytes,
                    args.TodayTotalUploadBytes);
            }
        }
        else
        {
            _floatingWindow?.Hide();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e, allowMaximizeToggle: true);

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseToTray_Click(object sender, RoutedEventArgs e) => Close();

    private void TabRealtime_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_isHistoryTab) return;
        _searchDebounceTimer.Stop();
        _isHistoryTab = false;
        RealtimePanel.Visibility = Visibility.Visible;
        HistoryPanel.Visibility = Visibility.Collapsed;

        TabRealtimeLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        TabRealtimeLabel.FontWeight = FontWeights.SemiBold;
        TabRealtimeBar.Visibility = Visibility.Visible;

        TabHistoryLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        TabHistoryLabel.FontWeight = FontWeights.Normal;
        TabHistoryBar.Visibility = Visibility.Collapsed;

        ApplyRealtimeSnapshotsToCollection();
    }

    private void TabHistory_Click(object sender, MouseButtonEventArgs e)
    {
        if (_isHistoryTab) return;
        _searchDebounceTimer.Stop();
        _isHistoryTab = true;
        RealtimePanel.Visibility = Visibility.Collapsed;
        HistoryPanel.Visibility = Visibility.Visible;

        TabHistoryLabel.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        TabHistoryLabel.FontWeight = FontWeights.SemiBold;
        TabHistoryBar.Visibility = Visibility.Visible;

        TabRealtimeLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        TabRealtimeLabel.FontWeight = FontWeights.Normal;
        TabRealtimeBar.Visibility = Visibility.Collapsed;

        _ = RefreshHistoryViewAsync();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        _searchDebounceTimer.Stop();
        if (_isHistoryTab)
            _ = RefreshHistoryViewAsync();
        else
            ApplyRealtimeSnapshotsToCollection();
    }

    // =========================================================================
    // Realtime Table Sorting, Filtering & Row Actions
    // =========================================================================
    private void RtSortName_Click(object sender, RoutedEventArgs e) => SetRealtimeSort("Name", defaultDesc: false);
    private void RtSortDown_Click(object sender, RoutedEventArgs e) => SetRealtimeSort("Down", defaultDesc: true);
    private void RtSortUp_Click(object sender, RoutedEventArgs e) => SetRealtimeSort("Up", defaultDesc: true);
    private void RtSortConn_Click(object sender, RoutedEventArgs e) => SetRealtimeSort("Conn", defaultDesc: true);

    private void SetRealtimeSort(string col, bool defaultDesc)
    {
        _rtSortDesc = _rtSortColumn == col ? !_rtSortDesc : defaultDesc;
        _rtSortColumn = col;

        RtSortNameBtn.Content = "程序名称  " + (_rtSortColumn == "Name" ? (_rtSortDesc ? "▼" : "▲") : "⇅");
        RtSortDownBtn.Content = "下载速度  " + (_rtSortColumn == "Down" ? (_rtSortDesc ? "▼" : "▲") : "⇅");
        RtSortUpBtn.Content = "上传速度  " + (_rtSortColumn == "Up" ? (_rtSortDesc ? "▼" : "▲") : "⇅");
        RtSortConnBtn.Content = "连接数  " + (_rtSortColumn == "Conn" ? (_rtSortDesc ? "▼" : "▲") : "⇅");

        ApplyRealtimeSnapshotsToCollection();
    }

    private void RtCategoryFilter_Click(object sender, RoutedEventArgs e)
    {
        var cm = new ContextMenu();
        AddCategoryMenuItem(cm, "全部类别", null, _rtCategoryFilter, val =>
        {
            _rtCategoryFilter = val;
            RtCategoryFilterBtn.Content = "程序类别  ▽";
            ApplyRealtimeSnapshotsToCollection();
        });
        AddCategoryMenuItem(cm, "第三方程序", AppCategory.ThirdParty, _rtCategoryFilter, val =>
        {
            _rtCategoryFilter = val;
            RtCategoryFilterBtn.Content = "第三方程序 ▽";
            ApplyRealtimeSnapshotsToCollection();
        });
        AddCategoryMenuItem(cm, "系统程序", AppCategory.SystemApp, _rtCategoryFilter, val =>
        {
            _rtCategoryFilter = val;
            RtCategoryFilterBtn.Content = "系统程序 ▽";
            ApplyRealtimeSnapshotsToCollection();
        });
        AddCategoryMenuItem(cm, "无效程序", AppCategory.InvalidApp, _rtCategoryFilter, val =>
        {
            _rtCategoryFilter = val;
            RtCategoryFilterBtn.Content = "无效程序 ▽";
            ApplyRealtimeSnapshotsToCollection();
        });

        cm.PlacementTarget = RtCategoryFilterBtn;
        cm.IsOpen = true;
    }

    private static void AddCategoryMenuItem(ContextMenu cm, string header, AppCategory? cat, AppCategory? current, Action<AppCategory?> onPick)
    {
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            IsChecked = current == cat,
        };
        item.Click += (_, _) => onPick(cat);
        cm.Items.Add(item);
    }

    private void RtToggleExpand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RealtimeRowViewModel vm })
        {
            vm.IsExpanded = !vm.IsExpanded;
            if (vm.IsExpanded)
            {
                var snap = _latestSnapshots.FirstOrDefault(s => string.Equals(s.Metadata.AppKey, vm.AppKey, StringComparison.OrdinalIgnoreCase));
                if (snap != null) vm.RefreshInlineConnections(snap.Connections);
            }
        }
    }

    private void RtLimitSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RealtimeRowViewModel vm })
        {
            OpenSpeedLimitEditor(vm.ExeName, vm.DisplayName, vm.ExePath, vm.Category, vm.Icon);
        }
    }

    private void RtMoreActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RealtimeRowViewModel vm } btn) return;

        var cm = new ContextMenu();
        if (vm.CanThrottle)
        {
            var itemLimit = new MenuItem { Header = "设置网速限制..." };
            itemLimit.Click += (_, _) => OpenSpeedLimitEditor(vm.ExeName, vm.DisplayName, vm.ExePath, vm.Category, vm.Icon);
            cm.Items.Add(itemLimit);

            var itemBlock = new MenuItem { Header = vm.BlockMenuHeader };
            itemBlock.Click += (_, _) => ToggleQuickBlockApp(vm.ExeName, vm.DisplayName, vm.ExePath, vm.Category);
            cm.Items.Add(itemBlock);
        }

        var itemConns = new MenuItem { Header = "查看该程序连接详情" };
        itemConns.Click += (_, _) => ShowAllConnectionsWindow(vm.AppKey);
        cm.Items.Add(itemConns);

        if (!string.IsNullOrWhiteSpace(vm.ExePath))
        {
            cm.Items.Add(new Separator());

            var itemLocate = new MenuItem { Header = "定位文件所在目录", IsEnabled = File.Exists(vm.ExePath) };
            itemLocate.Click += (_, _) => LocateFileInExplorer(vm.ExePath);
            cm.Items.Add(itemLocate);

            var itemCopy = new MenuItem { Header = "复制程序路径" };
            itemCopy.Click += (_, _) => { try { Clipboard.SetText(vm.ExePath); } catch { } };
            cm.Items.Add(itemCopy);
        }

        if (vm.CanThrottle && !FormatUtils.IsCriticalSystemOrSecurityApp(vm.ExeName, vm.Category))
        {
            cm.Items.Add(new Separator());
            var itemKill = new MenuItem { Header = "结束该程序进程" };
            itemKill.Click += (_, _) => ConfirmAndKillProcess(vm.ExeName);
            cm.Items.Add(itemKill);
        }

        cm.PlacementTarget = btn;
        cm.IsOpen = true;
    }

    private void OpenSpeedLimitEditor(string exeName, string displayName, string exePath, AppCategory cat, ImageSource? icon)
    {
        if (FormatUtils.IsNonThrottlableKernelProcess(exeName))
            return;
        var existing = _store.FindMatchingRule(exeName, exePath);
        var dlg = new EditSpeedLimitDialog(exeName, displayName, exePath, cat, icon, existing)
        {
            Owner = IsVisible ? this : null
        };
        if (dlg.ShowDialog() == true)
        {
            if (dlg.RequestRemove && existing != null)
            {
                _store.RemoveRule(existing.Id);
            }
            else if (dlg.ResultRule != null)
            {
                if (existing != null && !string.Equals(existing.Id, dlg.ResultRule.Id, StringComparison.OrdinalIgnoreCase))
                    _store.RemoveRule(existing.Id);
                _store.UpsertRule(dlg.ResultRule);
            }
        }
    }

    private void ToggleQuickBlockApp(string exeName, string displayName, string exePath, AppCategory cat)
    {
        var existing = _store.FindMatchingRule(exeName, exePath);
        if (existing != null && existing.IsBlocked)
        {
            if (existing.DownloadLimitBytesPerSec > 0 || existing.UploadLimitBytesPerSec > 0)
            {
                existing.IsBlocked = false;
                _store.UpsertRule(existing);
            }
            else
            {
                _store.RemoveRule(existing.Id);
            }
            return;
        }

        if (FormatUtils.IsCriticalSystemOrSecurityApp(exeName, cat))
        {
            if (!GlassMessageDialog.ShowConfirm(
                    IsVisible ? this : null,
                    "谨慎操作提醒",
                    $"「{exeName}」属于系统核心或杀毒安全组件，禁止其联网可能导致网络异常或安全更新失败。确定仍要禁止吗？"))
                return;
        }

        var rule = existing ?? new SpeedLimitRule
        {
            ExeName = exeName,
            DisplayName = displayName,
            ExePath = exePath,
            MatchByFileName = true,
        };
        rule.IsBlocked = true;
        rule.Enabled = true;
        _store.UpsertRule(rule);
    }

    private static void LocateFileInExplorer(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{exePath}\"",
                UseShellExecute = true,
            });
        }
        catch { }
    }

    private void ConfirmAndKillProcess(string exeName)
    {
        if (!GlassMessageDialog.ShowConfirm(
                IsVisible ? this : null,
                "结束进程确认",
                $"确定要强制关闭所有正在运行的「{exeName}」进程吗？未保存的数据可能会丢失。"))
            return;

        string targetName = System.IO.Path.GetFileNameWithoutExtension(exeName);
        int killed = 0;
        bool skippedSelf = false;
        foreach (var p in Process.GetProcessesByName(targetName))
        {
            try
            {
                if (p.Id == Environment.ProcessId)
                {
                    skippedSelf = true;
                    continue;
                }
                p.Kill();
                killed++;
            }
            catch { }
            finally { p.Dispose(); }
        }

        if (killed == 0)
        {
            GlassMessageDialog.ShowInfo(
                IsVisible ? this : null,
                "结束进程失败",
                skippedSelf
                    ? "无法直接强制结束流量监控自身，请通过系统托盘右键「彻底退出程序」安全退出。"
                    : "未能终止该进程（可能已退出或需要管理员权限）。");
        }
    }

    private void OpenAllConnections_Click(object sender, RoutedEventArgs e) => ShowAllConnectionsWindow(null);

    private void ShowAllConnectionsWindow(string? expandAppKey)
    {
        if (_connectionsWindow != null && _connectionsWindow.IsLoaded)
        {
            _restoreConnectionsOnShow = false;
            RestoreAndActivateChildWindow(_connectionsWindow);
            _connectionsWindow.ExpandAndReload(expandAppKey);
            return;
        }

        _connectionsWindow = new AllConnectionsWindow(_store, _metaCache, expandAppKey)
        {
            Owner = IsVisible ? this : null
        };
        _connectionsWindow.Closed += (_, _) =>
        {
            _connectionsWindow = null;
            _restoreConnectionsOnShow = false;
        };
        _connectionsWindow.Show();
    }

    private void OpenSpeedLimits_Click(object sender, RoutedEventArgs e) => OpenSpeedLimitListWindow();

    private void OpenSpeedLimitListWindow()
    {
        if (_speedLimitWindow != null && _speedLimitWindow.IsLoaded)
        {
            _restoreSpeedLimitOnShow = false;
            RestoreAndActivateChildWindow(_speedLimitWindow);
            return;
        }

        _speedLimitWindow = new SpeedLimitListWindow(_store, _metaCache)
        {
            Owner = IsVisible ? this : null
        };
        _speedLimitWindow.Closed += (_, _) =>
        {
            _speedLimitWindow = null;
            _restoreSpeedLimitOnShow = false;
        };
        _speedLimitWindow.Show();
    }

    // =========================================================================
    // History View (Async Off-Thread Query) & Dual-Month Calendar Range Picker
    // =========================================================================
    private void UpdateDateRangeButtonLabel()
    {
        if (!_histStartDate.HasValue || !_histEndDate.HasValue)
        {
            DateRangePickerBtn.Content = "全部历史记录   📅";
        }
        else
        {
            DateRangePickerBtn.Content = $"{_histStartDate.Value:yyyy/MM/dd}  —  {_histEndDate.Value:yyyy/MM/dd}   📅";
        }
    }

    private void SyncDefaultHistoryDateToTodayIfNeeded()
    {
        // 24/7 midnight rollover: advance default single-day range to today if user hasn't picked a custom range
        if (!_histUserPickedCustomRange)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (_histStartDate != today || _histEndDate != today)
            {
                _histStartDate = today;
                _histEndDate = today;
                _calRightMonth = new DateOnly(today.Year, today.Month, 1);
                UpdateDateRangeButtonLabel();
            }
        }
    }

    private async Task RefreshHistoryViewAsync()
    {
        if (_isExiting) return;

        SyncDefaultHistoryDateToTodayIfNeeded();

        long version = Interlocked.Increment(ref _historyQueryVersion);
        long rulesSeqAtStart = Volatile.Read(ref _rulesChangedSeq);
        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _historyLoadCts, cts);
        try { prevCts?.Cancel(); } catch { }
        var ct = cts.Token;

        var startDate = _histStartDate;
        var endDate = _histEndDate;
        var catFilter = _histCategoryFilter;
        var sortCol = _histSortColumn;
        var sortDesc = _histSortDesc;
        string kw = (SearchBox.Text ?? "").Trim();

        try
        {
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var (totalDown, totalUp, entries) = _store.QueryHistory(startDate, endDate);
                var vms = new List<HistoryRowViewModel>(entries.Count);

                foreach (var item in entries)
                {
                    ct.ThrowIfCancellationRequested();

                    string safeItemExe = item.ExeName ?? "";
                    string safeItemDisplay = item.DisplayName ?? "";
                    var meta = _metaCache.ResolveFromStored(item.AppKey ?? "", safeItemExe, safeItemDisplay, item.ExePath ?? "");
                    if (catFilter.HasValue && meta.Category != catFilter.Value)
                        continue;

                    string safeMetaExe = meta.ExeName ?? "";
                    string safeMetaDisplay = meta.DisplayName ?? "";
                    string safeMetaPath = meta.ExePath ?? "";

                    if (!string.IsNullOrEmpty(kw) &&
                        !safeMetaExe.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                        !safeMetaDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                        !safeItemExe.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                        !safeItemDisplay.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var row = new HistoryRowViewModel
                    {
                        AppKey = meta.AppKey ?? "",
                        ExeName = safeMetaExe,
                        DisplayName = safeMetaDisplay,
                        ExePath = safeMetaPath,
                        Category = meta.Category,
                        Icon = meta.Icon,
                        DownloadBytes = item.DownloadBytes,
                        UploadBytes = item.UploadBytes,
                    };
                    row.ApplyRuleBadge(_store.FindMatchingRule(safeMetaExe, safeMetaPath));
                    vms.Add(row);
                }

                ct.ThrowIfCancellationRequested();

                IEnumerable<HistoryRowViewModel> sorted = (sortCol, sortDesc) switch
                {
                    ("Name", false) => vms
                        .OrderBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    ("Name", true) => vms
                        .OrderByDescending(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    ("Down", false) => vms
                        .OrderBy(x => x.DownloadBytes)
                        .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    ("Down", true) => vms
                        .OrderByDescending(x => x.DownloadBytes)
                        .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    ("Up", false) => vms
                        .OrderBy(x => x.UploadBytes)
                        .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    ("Up", true) => vms
                        .OrderByDescending(x => x.UploadBytes)
                        .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    ("Total", false) => vms
                        .OrderBy(x => x.TotalBytes)
                        .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                    _ => vms
                        .OrderByDescending(x => x.TotalBytes)
                        .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(x => x.AppKey, StringComparer.OrdinalIgnoreCase),
                };

                return (totalDown, totalUp, FinalList: sorted.ToList());
            }, ct);

            if (_isExiting || ct.IsCancellationRequested || Volatile.Read(ref _historyQueryVersion) != version)
                return;

            HistTotalDownText.Text = FormatUtils.FormatBytes(result.totalDown);
            HistTotalUpText.Text = FormatUtils.FormatBytes(result.totalUp);
            _historyRows = result.FinalList;
            if (Volatile.Read(ref _rulesChangedSeq) != rulesSeqAtStart)
            {
                foreach (var vm in _historyRows)
                {
                    vm.ApplyRuleBadge(_store.FindMatchingRule(vm.ExeName, vm.ExePath));
                }
            }
            HistoryItemsControl.ItemsSource = _historyRows;
            HistoryEmptyText.Visibility = _historyRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search/filter/tab query
        }
        catch
        {
            // Ignore transient shutdown exceptions
        }
        finally
        {
            Interlocked.CompareExchange(ref _historyLoadCts, null, cts);
            cts.Dispose();
        }
    }

    private void HistSortName_Click(object sender, RoutedEventArgs e) => SetHistorySort("Name", defaultDesc: false);
    private void HistSortDown_Click(object sender, RoutedEventArgs e) => SetHistorySort("Down", defaultDesc: true);
    private void HistSortUp_Click(object sender, RoutedEventArgs e) => SetHistorySort("Up", defaultDesc: true);
    private void HistSortTotal_Click(object sender, RoutedEventArgs e) => SetHistorySort("Total", defaultDesc: true);

    private void SetHistorySort(string col, bool defaultDesc)
    {
        _histSortDesc = _histSortColumn == col ? !_histSortDesc : defaultDesc;
        _histSortColumn = col;

        HistSortNameBtn.Content = "程序名称  " + (_histSortColumn == "Name" ? (_histSortDesc ? "▼" : "▲") : "⇅");
        HistSortDownBtn.Content = "下载流量  " + (_histSortColumn == "Down" ? (_histSortDesc ? "▼" : "▲") : "⇅");
        HistSortUpBtn.Content = "上传流量  " + (_histSortColumn == "Up" ? (_histSortDesc ? "▼" : "▲") : "⇅");
        HistSortTotalBtn.Content = "合计流量  " + (_histSortColumn == "Total" ? (_histSortDesc ? "▼" : "▲") : "⇅");

        _ = RefreshHistoryViewAsync();
    }

    private void HistCategoryFilter_Click(object sender, RoutedEventArgs e)
    {
        var cm = new ContextMenu();
        AddCategoryMenuItem(cm, "全部类别", null, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "程序类别  ▽";
            _ = RefreshHistoryViewAsync();
        });
        AddCategoryMenuItem(cm, "第三方程序", AppCategory.ThirdParty, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "第三方程序 ▽";
            _ = RefreshHistoryViewAsync();
        });
        AddCategoryMenuItem(cm, "系统程序", AppCategory.SystemApp, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "系统程序 ▽";
            _ = RefreshHistoryViewAsync();
        });
        AddCategoryMenuItem(cm, "无效程序", AppCategory.InvalidApp, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "无效程序 ▽";
            _ = RefreshHistoryViewAsync();
        });

        cm.PlacementTarget = HistCategoryFilterBtn;
        cm.IsOpen = true;
    }

    private void HistLimitSpeed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: HistoryRowViewModel vm })
        {
            OpenSpeedLimitEditor(vm.ExeName, vm.DisplayName, vm.ExePath, vm.Category, vm.Icon);
        }
    }

    private void HistMoreActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: HistoryRowViewModel vm } btn) return;

        var cm = new ContextMenu();
        if (vm.CanThrottle)
        {
            var itemLimit = new MenuItem { Header = "设置网速限制..." };
            itemLimit.Click += (_, _) => OpenSpeedLimitEditor(vm.ExeName, vm.DisplayName, vm.ExePath, vm.Category, vm.Icon);
            cm.Items.Add(itemLimit);

            var itemBlock = new MenuItem { Header = vm.BlockMenuHeader };
            itemBlock.Click += (_, _) => ToggleQuickBlockApp(vm.ExeName, vm.DisplayName, vm.ExePath, vm.Category);
            cm.Items.Add(itemBlock);

            cm.Items.Add(new Separator());
        }

        var itemLocate = new MenuItem { Header = "定位文件所在目录", IsEnabled = !string.IsNullOrWhiteSpace(vm.ExePath) && File.Exists(vm.ExePath) };
        itemLocate.Click += (_, _) => LocateFileInExplorer(vm.ExePath);
        cm.Items.Add(itemLocate);

        var itemCopy = new MenuItem { Header = "复制程序路径", IsEnabled = !string.IsNullOrWhiteSpace(vm.ExePath) };
        itemCopy.Click += (_, _) => { try { Clipboard.SetText(vm.ExePath); } catch { } };
        cm.Items.Add(itemCopy);

        cm.PlacementTarget = btn;
        cm.IsOpen = true;
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_isClearingHistory || _isExiting) return;

        if (!GlassMessageDialog.ShowConfirm(
                IsVisible ? this : null,
                "清空历史流量",
                "确定要清空全部已记录的历史流量统计数据吗？该操作不可撤销。",
                "清空",
                "取消"))
        {
            return;
        }

        if (_isClearingHistory || _isExiting) return;
        _isClearingHistory = true;
        var btn = sender as Button;
        if (btn != null) btn.IsEnabled = false;
        try
        {
            await Task.Run(_store.ClearHistory);
            if (_isExiting) return;
            await RefreshHistoryViewAsync();
        }
        catch (Exception ex)
        {
            if (!_isExiting)
            {
                GlassMessageDialog.ShowInfo(IsVisible ? this : null, "清空失败", ex.Message);
            }
        }
        finally
        {
            _isClearingHistory = false;
            if (btn != null && !_isExiting) btn.IsEnabled = true;
        }
    }

    // Dual-Month Calendar Logic
    private void DateRangePickerBtn_Click(object sender, RoutedEventArgs e)
    {
        _tempStartDate = _histStartDate;
        _tempEndDate = _histEndDate;
        _awaitingSecondClick = false;

        var anchor = _histEndDate ?? DateOnly.FromDateTime(DateTime.Now);
        _calRightMonth = new DateOnly(anchor.Year, anchor.Month, 1);

        if (DateRangePickerBtn.ActualWidth > 0)
        {
            CalendarPopup.HorizontalOffset = DateRangePickerBtn.ActualWidth - 540.0;
        }

        RenderDualCalendar();
        CalendarPopup.IsOpen = true;
    }

    private void CalPrevYear_Click(object sender, RoutedEventArgs e)
    {
        _calRightMonth = _calRightMonth.AddYears(-1);
        RenderDualCalendar();
    }

    private void CalPrevMonth_Click(object sender, RoutedEventArgs e)
    {
        _calRightMonth = _calRightMonth.AddMonths(-1);
        RenderDualCalendar();
    }

    private void CalNextMonth_Click(object sender, RoutedEventArgs e)
    {
        _calRightMonth = _calRightMonth.AddMonths(1);
        RenderDualCalendar();
    }

    private void CalNextYear_Click(object sender, RoutedEventArgs e)
    {
        _calRightMonth = _calRightMonth.AddYears(1);
        RenderDualCalendar();
    }

    private void RenderDualCalendar()
    {
        var leftMonth = _calRightMonth.AddMonths(-1);
        CalLeftTitle.Text = $"{leftMonth.Year}年 {leftMonth.Month}月";
        CalRightTitle.Text = $"{_calRightMonth.Year}年 {_calRightMonth.Month}月";

        PopulateMonthGrid(CalLeftDaysGrid, leftMonth);
        PopulateMonthGrid(CalRightDaysGrid, _calRightMonth);
    }

    private void PopulateMonthGrid(System.Windows.Controls.Primitives.UniformGrid grid, DateOnly firstOfMonth)
    {
        grid.Children.Clear();

        // Monday = 0 .. Sunday = 6
        int dowOffset = ((int)firstOfMonth.DayOfWeek + 6) % 7;
        var startCellDate = firstOfMonth.AddDays(-dowOffset);

        var dayBtnStyle = TryFindResource("CalendarDayButtonStyle") as Style;

        for (int i = 0; i < 42; i++)
        {
            var cellDate = startCellDate.AddDays(i);
            bool inCurrentMonth = cellDate.Month == firstOfMonth.Month && cellDate.Year == firstOfMonth.Year;

            bool isEndpoint = (_tempStartDate.HasValue && cellDate == _tempStartDate.Value) ||
                              (_tempEndDate.HasValue && cellDate == _tempEndDate.Value);
            bool isInRange = _tempStartDate.HasValue && _tempEndDate.HasValue &&
                             cellDate > _tempStartDate.Value && cellDate < _tempEndDate.Value;

            var btn = new Button
            {
                Content = cellDate.Day.ToString(),
                Tag = cellDate,
                Margin = new Thickness(1.5),
                FontSize = 12,
                Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0),
                FontWeight = isEndpoint ? FontWeights.Bold : FontWeights.Normal,
            };

            if (dayBtnStyle != null)
            {
                btn.Style = dayBtnStyle;
            }

            if (isEndpoint)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
                btn.Foreground = CalendarEndpointForeground;
            }
            else if (isInRange)
            {
                btn.SetResourceReference(Control.BackgroundProperty, "AccentSoftBgBrush");
                btn.SetResourceReference(Control.ForegroundProperty, inCurrentMonth ? "PrimaryTextBrush" : "MutedTextBrush");
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.SetResourceReference(Control.ForegroundProperty, inCurrentMonth ? "PrimaryTextBrush" : "MutedTextBrush");
            }

            btn.Click += CalendarDayCell_Click;
            grid.Children.Add(btn);
        }
    }

    private void CalendarDayCell_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DateOnly clicked }) return;

        if (!_awaitingSecondClick || !_tempStartDate.HasValue)
        {
            _tempStartDate = clicked;
            _tempEndDate = clicked;
            _awaitingSecondClick = true;
        }
        else
        {
            if (clicked < _tempStartDate.Value)
            {
                _tempEndDate = _tempStartDate.Value;
                _tempStartDate = clicked;
            }
            else
            {
                _tempEndDate = clicked;
            }
            _awaitingSecondClick = false;
        }
        RenderDualCalendar();
    }

    private void CalPresetToday_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _tempStartDate = today;
        _tempEndDate = today;
        _awaitingSecondClick = false;
        _calRightMonth = new DateOnly(today.Year, today.Month, 1);
        RenderDualCalendar();
    }

    private void CalPreset3Days_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _tempStartDate = today.AddDays(-2);
        _tempEndDate = today;
        _awaitingSecondClick = false;
        _calRightMonth = new DateOnly(today.Year, today.Month, 1);
        RenderDualCalendar();
    }

    private void CalPreset7Days_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _tempStartDate = today.AddDays(-6);
        _tempEndDate = today;
        _awaitingSecondClick = false;
        _calRightMonth = new DateOnly(today.Year, today.Month, 1);
        RenderDualCalendar();
    }

    private void CalPreset30Days_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _tempStartDate = today.AddDays(-29);
        _tempEndDate = today;
        _awaitingSecondClick = false;
        _calRightMonth = new DateOnly(today.Year, today.Month, 1);
        RenderDualCalendar();
    }

    private void CalPresetAll_Click(object sender, RoutedEventArgs e)
    {
        _tempStartDate = null;
        _tempEndDate = null;
        _awaitingSecondClick = false;
        RenderDualCalendar();
    }

    private void CalConfirm_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _histStartDate = _tempStartDate;
        _histEndDate = _tempEndDate;
        _histUserPickedCustomRange = !(_histStartDate == today && _histEndDate == today);
        CalendarPopup.IsOpen = false;
        UpdateDateRangeButtonLabel();
        _ = RefreshHistoryViewAsync();
    }
}
