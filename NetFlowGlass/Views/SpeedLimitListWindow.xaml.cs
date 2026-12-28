using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;
using NetFlowGlass.ViewModels;

namespace NetFlowGlass.Views;

public partial class SpeedLimitListWindow : Window
{
    private readonly ConfigAndHistoryStore _store;
    private readonly ProcessMetadataCache _metaCache;
    private List<SpeedLimitRuleRowViewModel> _cachedRows = new();
    private string _sortCol = "Up";
    private bool _sortDesc = true;
    private volatile bool _isClosed;

    public SpeedLimitListWindow(ConfigAndHistoryStore store, ProcessMetadataCache metaCache)
    {
        InitializeComponent();
        _store = store;
        _metaCache = metaCache;

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        _store.RulesChanged += OnRulesChanged;

        RefreshList();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _store.RulesChanged -= OnRulesChanged;
        base.OnClosed(e);
    }

    private void OnRulesChanged()
    {
        if (_isClosed) return;
        Dispatcher.InvokeAsync(RefreshList);
    }

    private void RefreshList()
    {
        if (_isClosed) return;

        var rules = _store.GetRulesSnapshot();
        _cachedRows = rules.Select(r =>
        {
            var meta = _metaCache.ResolveFromStored(r.Id, r.ExeName, r.DisplayName, r.ExePath);
            return new SpeedLimitRuleRowViewModel
            {
                Rule = r,
                Icon = meta.Icon,
            };
        }).ToList();

        ApplySortAndBind();
    }

    private void ApplySortAndBind()
    {
        if (_isClosed) return;

        UpdateSortHeaderGlyphs();

        IEnumerable<SpeedLimitRuleRowViewModel> rows = (_sortCol, _sortDesc) switch
        {
            ("Name", false) => _cachedRows.OrderBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Name", true)  => _cachedRows.OrderByDescending(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Down", false) => _cachedRows
                .OrderByDescending(x => x.Rule.IsBlocked)
                .ThenBy(x => x.Rule.DownloadLimitBytesPerSec <= 0 ? long.MaxValue : x.Rule.DownloadLimitBytesPerSec)
                .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Down", true)  => _cachedRows
                .OrderByDescending(x => x.Rule.IsBlocked)
                .ThenByDescending(x => x.Rule.DownloadLimitBytesPerSec)
                .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            ("Up", false)   => _cachedRows
                .OrderByDescending(x => x.Rule.IsBlocked)
                .ThenBy(x => x.Rule.UploadLimitBytesPerSec <= 0 ? long.MaxValue : x.Rule.UploadLimitBytesPerSec)
                .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
            _               => _cachedRows
                .OrderByDescending(x => x.Rule.IsBlocked)
                .ThenByDescending(x => x.Rule.UploadLimitBytesPerSec)
                .ThenBy(x => x.ExeName, StringComparer.OrdinalIgnoreCase),
        };

        var finalList = rows.ToList();
        CountText.Text = finalList.Count.ToString(CultureInfo.InvariantCulture);
        RulesItemsControl.ItemsSource = finalList;
        EmptyStatePanel.Visibility = finalList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSortHeaderGlyphs()
    {
        SortNameBtn.Content = "程序名称  " + (_sortCol == "Name" ? (_sortDesc ? "▼" : "▲") : "⇅");
        SortDownBtn.Content = "限制下载  " + (_sortCol == "Down" ? (_sortDesc ? "▼" : "▲") : "⇅");
        SortUpBtn.Content = "限制上传  " + (_sortCol == "Up" ? (_sortDesc ? "▼" : "▲") : "⇅");
    }

    private void SortByName_Click(object sender, RoutedEventArgs e)
    {
        _sortDesc = _sortCol == "Name" ? !_sortDesc : false;
        _sortCol = "Name";
        ApplySortAndBind();
    }

    private void SortByDown_Click(object sender, RoutedEventArgs e)
    {
        _sortDesc = _sortCol == "Down" ? !_sortDesc : true;
        _sortCol = "Down";
        ApplySortAndBind();
    }

    private void SortByUp_Click(object sender, RoutedEventArgs e)
    {
        _sortDesc = _sortCol == "Up" ? !_sortDesc : true;
        _sortCol = "Up";
        ApplySortAndBind();
    }

    private void AddPcdnPresets_Click(object sender, RoutedEventArgs e)
    {
        int added = _store.AddCommonPcdnUploadPresets();
        if (added > 0)
        {
            GlassMessageDialog.ShowInfo(this, "防 PCDN 预设已添加", $"已成功添加 {added} 条常见客户端（腾讯视频、爱奇艺、优酷、百度网盘、迅雷等）后台上传限速保护规则。");
        }
        else
        {
            GlassMessageDialog.ShowInfo(this, "预设已存在", "常见防 PCDN 上传保护名单均已在限速列表中。");
        }
    }

    private void AddManualExe_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "选择需要限速的应用程序 (.exe)",
            Filter = "可执行程序 (*.exe)|*.exe",
            CheckFileExists = true,
        };

        if (ofd.ShowDialog(this) != true) return;

        if (!string.Equals(Path.GetExtension(ofd.FileName), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            GlassMessageDialog.ShowInfo(this, "无效文件", "请选择扩展名为 .exe 的可执行程序文件。");
            return;
        }

        var meta = _metaCache.ResolveByPath(ofd.FileName, checkFileExists: true);
        if (string.IsNullOrWhiteSpace(meta.ExeName) || FormatUtils.IsNonThrottlableKernelProcess(meta.ExeName))
        {
            GlassMessageDialog.ShowInfo(this, "不可限速", "该系统内核进程或无效程序不支持添加限速规则。");
            return;
        }

        var existing = _store.FindMatchingRule(meta.ExeName, meta.ExePath);
        var dlg = new EditSpeedLimitDialog(meta.ExeName, meta.DisplayName, meta.ExePath, meta.Category, meta.Icon, existing)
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

    private void EditDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SpeedLimitRuleRowViewModel vm })
            OpenEditor(vm, focusDownload: true);
    }

    private void EditUpload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SpeedLimitRuleRowViewModel vm })
            OpenEditor(vm, focusDownload: false);
    }

    private void OpenEditor(SpeedLimitRuleRowViewModel vm, bool focusDownload)
    {
        string oldId = vm.Rule.Id;
        var cat = FormatUtils.ClassifyExecutable(vm.ExeName, vm.Rule.ExePath, checkFileExists: false);
        var dlg = new EditSpeedLimitDialog(vm.ExeName, vm.DisplayName, vm.Rule.ExePath, cat, vm.Icon, vm.Rule, focusDownload)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true)
        {
            if (dlg.RequestRemove)
            {
                _store.RemoveRule(oldId);
            }
            else if (dlg.ResultRule != null)
            {
                if (!string.Equals(oldId, dlg.ResultRule.Id, StringComparison.OrdinalIgnoreCase))
                    _store.RemoveRule(oldId);
                _store.UpsertRule(dlg.ResultRule);
            }
        }
    }

    private void RemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SpeedLimitRuleRowViewModel vm })
        {
            _store.RemoveRule(vm.Rule.Id);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e, allowMaximizeToggle: true);
}
