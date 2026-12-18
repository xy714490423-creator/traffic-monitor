using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;
using NetFlowGlass.ViewModels;
using NetFlowGlass.Views;

namespace NetFlowGlass;

public partial class MainWindow : Window
{
    private readonly ConfigAndHistoryStore _store;
    private readonly ProcessMetadataCache _metaCache;
    private readonly TrafficEngine _engine;

    private readonly ObservableCollection<RealtimeRowViewModel> _realtimeRows = new();
    private readonly Dictionary<string, RealtimeRowViewModel> _realtimeMap = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<RealtimeAppSnapshot> _latestSnapshots = Array.Empty<RealtimeAppSnapshot>();

    // Realtime filter & sort state
    private bool _isHistoryTab;
    private AppCategory? _rtCategoryFilter;
    private string _rtSortColumn = "Up";
    private bool _rtSortDesc = true;

    // History filter, sort & dual-calendar state
    private AppCategory? _histCategoryFilter;
    private string _histSortColumn = "Up";
    private bool _histSortDesc = true;
    private DateOnly? _histStartDate;
    private DateOnly? _histEndDate;

    // Temporary calendar popup selection state
    private DateOnly _calRightMonth;
    private DateOnly? _tempStartDate;
    private DateOnly? _tempEndDate;
    private bool _awaitingSecondClick;

    // Tray & child windows
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private FloatingSpeedWindow? _floatingWindow;
    private AllConnectionsWindow? _connectionsWindow;
    private SpeedLimitListWindow? _speedLimitWindow;
    private UpdateDialog? _updateDialog;
    private UpdateCheckResult? _cachedUpdateResult;
    private bool _allowRealExit;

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

        RealtimeItemsControl.ItemsSource = _realtimeRows;

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        Closing += MainWindow_Closing;

        InitializeSystemTray();
        UpdateCheckBtn.Content = $"{UpdateService.CurrentDisplayVersion} 更新";
        SyncTopBarButtons();
        UpdateDateRangeButtonLabel();

        _store.RulesChanged += () => Dispatcher.InvokeAsync(() =>
        {
            UpdateRulesButtonCount();
            if (_isHistoryTab) RefreshHistoryView();
        });
        _store.SettingsChanged += () => Dispatcher.InvokeAsync(SyncTopBarButtons);
        _engine.TickUpdated += args => Dispatcher.InvokeAsync(() => OnEngineTick(args));

        UpdateRulesButtonCount();

        if (_store.GetSettings().ShowFloatingWidget)
        {
            EnsureFloatingWidgetVisible(true);
        }

        if (startMinimized)
        {
            Hide();
        }

        _ = CheckUpdateSilentlyOnStartupAsync();
    }

    private async Task CheckUpdateSilentlyOnStartupAsync()
    {
        try
        {
            await Task.Delay(3000);
            if (_allowRealExit) return;
            var res = await UpdateService.CheckForUpdateAsync();
            if (!res.Success || !res.HasUpdate || res.Manifest == null) return;

            _cachedUpdateResult = res;
            await Dispatcher.InvokeAsync(() =>
            {
                string disp = string.IsNullOrWhiteSpace(res.Manifest.DisplayVersion)
                    ? $"v{res.Manifest.Version}"
                    : res.Manifest.DisplayVersion;
                UpdateCheckBtn.Content = $"⬆ 新版 {disp}";
                if (IsVisible && _updateDialog == null)
                {
                    OpenUpdateDialog(res);
                }
            });
        }
        catch { }
    }

    private void UpdateCheckBtn_Click(object sender, RoutedEventArgs e) => OpenUpdateDialog(_cachedUpdateResult);

    private void OpenUpdateDialog(UpdateCheckResult? preloaded = null)
    {
        if (_updateDialog != null && _updateDialog.IsLoaded)
        {
            _updateDialog.Activate();
            return;
        }

        _updateDialog = new UpdateDialog(ExitApplicationCompletely, preloaded)
        {
            Owner = IsVisible ? this : null
        };
        _updateDialog.Closed += (_, _) => _updateDialog = null;
        _updateDialog.Show();
    }

    private void InitializeSystemTray()
    {
        try
        {
            System.Drawing.Icon? ico = null;
            string icoFile = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoFile))
            {
                ico = new System.Drawing.Icon(icoFile);
            }
            else if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                ico = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.Items.Add("打开流量监控", null, (_, _) => Dispatcher.Invoke(BringToFrontFromTray));
            menu.Items.Add("显示 / 隐藏网速悬浮窗", null, (_, _) => Dispatcher.Invoke(ToggleFloatingWidget));
            menu.Items.Add("切换白天 / 夜晚毛玻璃", null, (_, _) => Dispatcher.Invoke(ToggleDayNightTheme));
            menu.Items.Add("启用 / 暂停内核限速引擎", null, (_, _) => Dispatcher.Invoke(ToggleOrElevateEngine));
            menu.Items.Add("检查在线更新...", null, (_, _) => Dispatcher.Invoke(() =>
            {
                BringToFrontFromTray();
                OpenUpdateDialog(_cachedUpdateResult);
            }));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add("彻底退出程序", null, (_, _) => Dispatcher.Invoke(ExitApplicationCompletely));

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = ico ?? System.Drawing.SystemIcons.Shield,
                Text = "流量监控",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _trayIcon.MouseClick += (_, ev) =>
            {
                if (ev.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    Dispatcher.Invoke(BringToFrontFromTray);
                }
            };
        }
        catch
        {
            // Ignore tray init errors in restricted sessions
        }
    }

    public void BringToFrontFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ExitApplicationCompletely()
    {
        _allowRealExit = true;
        _floatingWindow?.Close();
        _connectionsWindow?.Close();
        _speedLimitWindow?.Close();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _engine.Dispose();
        Application.Current.Shutdown();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowRealExit && _store.GetSettings().MinimizeToTrayOnClose && _trayIcon != null)
        {
            e.Cancel = true;
            Hide();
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

        bool autoOn = StartupTaskHelper.IsAutoStartEnabled();
        AutoStartBtn.Content = autoOn ? "🚀 自启: 开" : "🚀 自启: 关";
    }

    private void UpdateRulesButtonCount()
    {
        int cnt = _store.GetRulesSnapshot().Count;
        OpenSpeedLimitsBtn.Content = cnt > 0 ? $"限速程序 ({cnt})" : "限速程序";
    }

    // =========================================================================
    // 1-Second Engine Tick Update (Zero-Flicker In-Place Diff)
    // =========================================================================
    private void OnEngineTick(RealtimeTickEventArgs args)
    {
        _latestSnapshots = args.Apps;

        string downStr = FormatUtils.FormatSpeed(args.TotalDownloadSpeed);
        string upStr = FormatUtils.FormatSpeed(args.TotalUploadSpeed);

        TotalDownSpeedText.Text = $"↓ {downStr}";
        TotalUpSpeedText.Text = $"↑ {upStr}";
        EngineStatusFooterText.Text = args.EngineStatusText;

        if (!args.IsElevated)
        {
            EngineDot.Fill = (Brush)FindResource("UpSpeedBrush");
            EngineShortText.Text = "普通权限（仅连接查看）";
        }
        else if (args.IsKernelMonitorActive)
        {
            EngineDot.Fill = (Brush)FindResource("SuccessBrush");
            EngineShortText.Text = args.IsShaperActive ? "监控+限速生效中" : "实时监控中";
        }
        else
        {
            EngineDot.Fill = (Brush)FindResource("MutedTextBrush");
            EngineShortText.Text = "引擎已暂停";
        }

        _floatingWindow?.UpdateMetrics(
            args.TotalDownloadSpeed,
            args.TotalUploadSpeed,
            args.TodayTotalDownloadBytes,
            args.TodayTotalUploadBytes);

        if (_trayIcon != null)
        {
            string tip = $"流量监控 ({UpdateService.CurrentDisplayVersion})\n下载: {downStr} | 上传: {upStr}";
            if (tip.Length > 63) tip = tip[..63];
            _trayIcon.Text = tip;
        }

        if (!_isHistoryTab)
        {
            ApplyRealtimeSnapshotsToCollection();
        }
    }

    private void ApplyRealtimeSnapshotsToCollection()
    {
        string kw = (SearchBox.Text ?? "").Trim();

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
            ("Name", false) => query.OrderBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Name", true)  => query.OrderByDescending(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Down", false) => query.OrderBy(s => s.DownloadSpeedBytesPerSec).ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Down", true)  => query.OrderByDescending(s => s.DownloadSpeedBytesPerSec).ThenByDescending(s => s.ConnectionCount),
            ("Up", false)   => query.OrderBy(s => s.UploadSpeedBytesPerSec).ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Up", true)    => query.OrderByDescending(s => s.UploadSpeedBytesPerSec).ThenByDescending(s => s.DownloadSpeedBytesPerSec).ThenByDescending(s => s.ConnectionCount),
            ("Conn", false) => query.OrderBy(s => s.ConnectionCount).ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Conn", true)  => query.OrderByDescending(s => s.ConnectionCount).ThenBy(s => s.Metadata.ExeName, StringComparer.OrdinalIgnoreCase),
            _               => query.OrderByDescending(s => s.UploadSpeedBytesPerSec).ThenByDescending(s => s.ConnectionCount),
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
                _realtimeMap[key] = vm;
                _realtimeRows.Insert(targetIdx, vm);
            }
            else
            {
                vm.UpdateFromSnapshot(snap);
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
                        Arguments = "--no-elevate",
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = AppContext.BaseDirectory,
                    };
                    Process.Start(psi);
                    ExitApplicationCompletely();
                }
            }
            catch
            {
                GlassMessageDialog.ShowInfo(this, "未授予管理员权限", "加载微软签名的 WinDivert 测速与限速驱动需要管理员权限，请在系统 UAC 提示中点击「是」。");
            }
            return;
        }

        bool current = _store.GetSettings().EngineEnabled;
        _store.UpdateSettings(s => s.EngineEnabled = !current);
        SyncTopBarButtons();
    }

    private void AutoStartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.IsElevated)
        {
            GlassMessageDialog.ShowInfo(this, "需要管理员权限", "请先点击「🔑 提权开启限速」以管理员模式运行，即可一键配置免弹窗开机静默自启。");
            return;
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        bool currentlyEnabled = StartupTaskHelper.IsAutoStartEnabled();
        if (StartupTaskHelper.SetAutoStart(!currentlyEnabled, exePath, out string msg))
        {
            SyncTopBarButtons();
            GlassMessageDialog.ShowInfo(this, "开机自启设置", msg);
        }
        else
        {
            GlassMessageDialog.ShowInfo(this, "设置失败", msg);
        }
    }

    private void ThemeSwitchBtn_Click(object sender, RoutedEventArgs e) => ToggleDayNightTheme();

    private void ToggleDayNightTheme()
    {
        bool nextDark = !_store.GetSettings().IsDarkMode;
        _store.UpdateSettings(s => s.IsDarkMode = nextDark);
        ThemeManager.ApplyTheme(nextDark);
        SyncTopBarButtons();
        if (CalendarPopup.IsOpen) RenderDualCalendar();
    }

    private void FloatingToggleBtn_Click(object sender, RoutedEventArgs e) => ToggleFloatingWidget();

    private void ToggleFloatingWidget()
    {
        bool show = !_store.GetSettings().ShowFloatingWidget;
        _store.UpdateSettings(s => s.ShowFloatingWidget = show);
        EnsureFloatingWidgetVisible(show);
    }

    private void EnsureFloatingWidgetVisible(bool visible)
    {
        if (visible)
        {
            if (_floatingWindow == null)
            {
                _floatingWindow = new FloatingSpeedWindow(_store, BringToFrontFromTray, ToggleDayNightTheme);
                _floatingWindow.Closed += (_, _) => _floatingWindow = null;
            }
            _floatingWindow.Show();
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
        _isHistoryTab = false;
        RealtimePanel.Visibility = Visibility.Visible;
        HistoryPanel.Visibility = Visibility.Collapsed;

        TabRealtimeLabel.Foreground = (Brush)FindResource("AccentBrush");
        TabRealtimeLabel.FontWeight = FontWeights.SemiBold;
        TabRealtimeBar.Visibility = Visibility.Visible;

        TabHistoryLabel.Foreground = (Brush)FindResource("SecondaryTextBrush");
        TabHistoryLabel.FontWeight = FontWeights.Normal;
        TabHistoryBar.Visibility = Visibility.Collapsed;

        ApplyRealtimeSnapshotsToCollection();
    }

    private void TabHistory_Click(object sender, MouseButtonEventArgs e)
    {
        if (_isHistoryTab) return;
        _isHistoryTab = true;
        RealtimePanel.Visibility = Visibility.Collapsed;
        HistoryPanel.Visibility = Visibility.Visible;

        TabHistoryLabel.Foreground = (Brush)FindResource("AccentBrush");
        TabHistoryLabel.FontWeight = FontWeights.SemiBold;
        TabHistoryBar.Visibility = Visibility.Visible;

        TabRealtimeLabel.Foreground = (Brush)FindResource("SecondaryTextBrush");
        TabRealtimeLabel.FontWeight = FontWeights.Normal;
        TabRealtimeBar.Visibility = Visibility.Collapsed;

        _store.FlushHistoryIfDirty();
        RefreshHistoryView();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (_isHistoryTab)
            RefreshHistoryView();
        else
            ApplyRealtimeSnapshotsToCollection();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e) => SearchBox.Text = "";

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
            RtCategoryFilterBtn.Content = val.HasValue ? $"{val.Value.ToDisplayText()} ▽" : "程序类别  ▽";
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
            Owner = this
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
            if (!GlassMessageDialog.ShowConfirm(this, "谨慎操作提醒", $"「{exeName}」属于系统核心或杀毒安全组件，禁止其联网可能导致网络异常或安全更新失败。确定仍要禁止吗？"))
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
        if (!GlassMessageDialog.ShowConfirm(this, "结束进程确认", $"确定要强制关闭所有正在运行的「{exeName}」进程吗？未保存的数据可能会丢失。"))
            return;

        string targetName = Path.GetFileNameWithoutExtension(exeName);
        int killed = 0;
        foreach (var p in Process.GetProcessesByName(targetName))
        {
            try
            {
                p.Kill();
                killed++;
            }
            catch { }
            finally { p.Dispose(); }
        }

        if (killed == 0)
        {
            GlassMessageDialog.ShowInfo(this, "结束进程失败", "未能终止该进程（可能已退出或需要管理员权限）。");
        }
    }

    private void OpenAllConnections_Click(object sender, RoutedEventArgs e) => ShowAllConnectionsWindow(null);

    private void ShowAllConnectionsWindow(string? expandAppKey)
    {
        if (_connectionsWindow != null && _connectionsWindow.IsLoaded)
        {
            _connectionsWindow.ReloadConnections();
            _connectionsWindow.Activate();
            return;
        }

        _connectionsWindow = new AllConnectionsWindow(_store, _metaCache, expandAppKey)
        {
            Owner = this
        };
        _connectionsWindow.Closed += (_, _) => _connectionsWindow = null;
        _connectionsWindow.Show();
    }

    private void OpenSpeedLimits_Click(object sender, RoutedEventArgs e)
    {
        if (_speedLimitWindow != null && _speedLimitWindow.IsLoaded)
        {
            _speedLimitWindow.Activate();
            return;
        }

        _speedLimitWindow = new SpeedLimitListWindow(_store, _metaCache)
        {
            Owner = this
        };
        _speedLimitWindow.Closed += (_, _) => _speedLimitWindow = null;
        _speedLimitWindow.Show();
    }

    // =========================================================================
    // History View & Dual-Month Calendar Range Picker (Screenshot 2)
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

    private void RefreshHistoryView()
    {
        var (totalDown, totalUp, entries) = _store.QueryHistory(_histStartDate, _histEndDate);
        HistTotalDownText.Text = FormatUtils.FormatBytes(totalDown);
        HistTotalUpText.Text = FormatUtils.FormatBytes(totalUp);

        string kw = (SearchBox.Text ?? "").Trim();
        var vms = new List<HistoryRowViewModel>(entries.Count);

        foreach (var item in entries)
        {
            var meta = _metaCache.ResolveFromStored(item.AppKey, item.ExeName, item.DisplayName, item.ExePath);
            if (_histCategoryFilter.HasValue && meta.Category != _histCategoryFilter.Value)
                continue;
            if (!string.IsNullOrEmpty(kw) &&
                !meta.ExeName.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                !meta.DisplayName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                continue;

            var row = new HistoryRowViewModel
            {
                AppKey = meta.AppKey,
                ExeName = meta.ExeName,
                DisplayName = meta.DisplayName,
                ExePath = meta.ExePath,
                Category = meta.Category,
                Icon = meta.Icon,
                DownloadBytes = item.DownloadBytes,
                UploadBytes = item.UploadBytes,
            };
            row.ApplyRuleBadge(_store.FindMatchingRule(meta.ExeName, meta.ExePath));
            vms.Add(row);
        }

        IEnumerable<HistoryRowViewModel> sorted = (_histSortColumn, _histSortDesc) switch
        {
            ("Name", false)  => vms.OrderBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Name", true)   => vms.OrderByDescending(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Down", false)  => vms.OrderBy(x => x.DownloadBytes),
            ("Down", true)   => vms.OrderByDescending(x => x.DownloadBytes),
            ("Up", false)    => vms.OrderBy(x => x.UploadBytes),
            ("Up", true)     => vms.OrderByDescending(x => x.UploadBytes),
            ("Total", false) => vms.OrderBy(x => x.TotalBytes),
            _                => vms.OrderByDescending(x => x.TotalBytes),
        };

        var finalList = sorted.ToList();
        HistoryItemsControl.ItemsSource = finalList;
        HistoryEmptyText.Visibility = finalList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

        RefreshHistoryView();
    }

    private void HistCategoryFilter_Click(object sender, RoutedEventArgs e)
    {
        var cm = new ContextMenu();
        AddCategoryMenuItem(cm, "全部类别", null, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "程序类别  ▽";
            RefreshHistoryView();
        });
        AddCategoryMenuItem(cm, "第三方程序", AppCategory.ThirdParty, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "第三方程序 ▽";
            RefreshHistoryView();
        });
        AddCategoryMenuItem(cm, "系统程序", AppCategory.SystemApp, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "系统程序 ▽";
            RefreshHistoryView();
        });
        AddCategoryMenuItem(cm, "无效程序", AppCategory.InvalidApp, _histCategoryFilter, val =>
        {
            _histCategoryFilter = val;
            HistCategoryFilterBtn.Content = "无效程序 ▽";
            RefreshHistoryView();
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

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (GlassMessageDialog.ShowConfirm(this, "清空历史流量", "确定要清空全部已记录的历史流量统计数据吗？该操作不可撤销。", "清空", "取消"))
        {
            _store.ClearHistory();
            RefreshHistoryView();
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

        var accentBrush = (Brush)FindResource("AccentBrush");
        var softRangeBrush = (Brush)FindResource("AccentSoftBgBrush");
        var primaryText = (Brush)FindResource("PrimaryTextBrush");
        var mutedText = (Brush)FindResource("MutedTextBrush");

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
                Background = isEndpoint ? accentBrush : (isInRange ? softRangeBrush : Brushes.Transparent),
                Foreground = isEndpoint
                    ? new SolidColorBrush(Color.FromRgb(17, 24, 39))
                    : (inCurrentMonth ? primaryText : mutedText),
                FontWeight = isEndpoint ? FontWeights.Bold : FontWeights.Normal,
            };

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
        RenderDualCalendar();
    }

    private void CalPreset7Days_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _tempStartDate = today.AddDays(-6);
        _tempEndDate = today;
        _awaitingSecondClick = false;
        RenderDualCalendar();
    }

    private void CalPreset30Days_Click(object sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        _tempStartDate = today.AddDays(-29);
        _tempEndDate = today;
        _awaitingSecondClick = false;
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
        _histStartDate = _tempStartDate;
        _histEndDate = _tempEndDate;
        CalendarPopup.IsOpen = false;
        UpdateDateRangeButtonLabel();
        RefreshHistoryView();
    }
}
