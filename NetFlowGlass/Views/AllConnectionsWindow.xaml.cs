using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;
using NetFlowGlass.ViewModels;

namespace NetFlowGlass.Views;

public partial class AllConnectionsWindow : Window
{
    private readonly ConfigAndHistoryStore _store;
    private readonly ProcessMetadataCache _metaCache;
    private readonly HashSet<string> _expandedKeys = new(StringComparer.OrdinalIgnoreCase);

    public AllConnectionsWindow(ConfigAndHistoryStore store, ProcessMetadataCache metaCache, string? initialExpandAppKey = null)
    {
        InitializeComponent();
        _store = store;
        _metaCache = metaCache;

        if (!string.IsNullOrWhiteSpace(initialExpandAppKey))
            _expandedKeys.Add(initialExpandAppKey);

        HideLocalCheck.IsChecked = _store.GetSettings().HideLocalConnections;
        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        ReloadConnections();
    }

    public void ReloadConnections()
    {
        var all = IpHelperNative.GetAllConnections();
        bool hideLocal = HideLocalCheck.IsChecked == true;
        string kw = (FilterBox.Text ?? "").Trim();

        var filtered = all.Where(c => !hideLocal || !c.IsLoopback).ToList();

        var grouped = new Dictionary<string, (ProcessMetadata Meta, List<ConnectionDetailItem> Items)>(StringComparer.OrdinalIgnoreCase);
        int totalConnCount = 0;

        foreach (var c in filtered)
        {
            if (c.ProcessId < 0) continue;
            var meta = _metaCache.ResolvePid(c.ProcessId);

            if (!string.IsNullOrEmpty(kw))
            {
                bool matchApp = meta.ExeName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                                meta.DisplayName.Contains(kw, StringComparison.OrdinalIgnoreCase);
                bool matchIp = c.LocalAddress.ToString().Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                               c.RemoteAddress.ToString().Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                               c.LocalPort.ToString().Contains(kw, StringComparison.Ordinal) ||
                               c.RemotePort.ToString().Contains(kw, StringComparison.Ordinal);
                if (!matchApp && !matchIp) continue;
            }

            if (!grouped.TryGetValue(meta.AppKey, out var bucket))
            {
                bucket = (meta, new List<ConnectionDetailItem>());
                grouped[meta.AppKey] = bucket;
            }

            bucket.Items.Add(new ConnectionDetailItem
            {
                ProcessId = c.ProcessId,
                ProtocolName = c.ProtocolName,
                LocalIp = c.LocalAddress.ToString(),
                LocalPort = c.LocalPort,
                RemoteIp = c.RemotePort == 0 ? "*" : c.RemoteAddress.ToString(),
                RemotePort = c.RemotePort,
                LocalEndpoint = $"{c.LocalAddress}:{c.LocalPort}",
                RemoteEndpoint = c.RemotePort == 0 ? "*:*" : $"{c.RemoteAddress}:{c.RemotePort}",
                StateText = c.StateText,
                CanCloseTcp = c.Protocol == 6 && !c.IsIPv6 && c.State == TcpState.Established,
                RawConnection = c,
            });
            totalConnCount++;
        }

        var vms = grouped.Values
            .OrderByDescending(g => g.Items.Count)
            .ThenBy(g => g.Meta.ExeName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ConnectionGroupViewModel
            {
                AppKey = g.Meta.AppKey,
                ExeName = g.Meta.ExeName,
                DisplayName = g.Meta.DisplayName,
                ExePath = g.Meta.ExePath,
                Icon = g.Meta.Icon,
                Connections = g.Items,
                IsExpanded = _expandedKeys.Contains(g.Meta.AppKey),
            })
            .ToList();

        AppCountText.Text = vms.Count.ToString();
        ConnCountText.Text = totalConnCount.ToString();
        GroupsList.ItemsSource = vms;
    }

    private void GroupHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ConnectionGroupViewModel vm })
        {
            vm.IsExpanded = !vm.IsExpanded;
            if (vm.IsExpanded)
                _expandedKeys.Add(vm.AppKey);
            else
                _expandedKeys.Remove(vm.AppKey);
        }
    }

    private void LimitGroupApp_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: ConnectionGroupViewModel vm })
        {
            var existing = _store.FindMatchingRule(vm.ExeName, vm.ExePath);
            var cat = FormatUtils.ClassifyExecutable(vm.ExeName, vm.ExePath, checkFileExists: false);
            var dlg = new EditSpeedLimitDialog(vm.ExeName, vm.DisplayName, vm.ExePath, cat, vm.Icon, existing)
            {
                Owner = this
            };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.RequestRemove && existing != null)
                    _store.RemoveRule(existing.Id);
                else if (dlg.ResultRule != null)
                    _store.UpsertRule(dlg.ResultRule);
            }
        }
    }

    private void CloseTcp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ConnectionDetailItem item } && item.RawConnection != null)
        {
            if (IpHelperNative.TryCloseTcpConnection(item.RawConnection))
            {
                ReloadConnections();
            }
            else
            {
                GlassMessageDialog.ShowInfo(this, "断开连接失败", "需要管理员权限才能强制重置该 TCP 连接。");
            }
        }
    }

    private void HideLocalCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool val = HideLocalCheck.IsChecked == true;
        _store.UpdateSettings(s => s.HideLocalConnections = val);
        ReloadConnections();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) ReloadConnections();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => ReloadConnections();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e, allowMaximizeToggle: true);
}
