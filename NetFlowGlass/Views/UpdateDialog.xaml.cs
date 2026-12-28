using System.ComponentModel;
using System.Windows;
using NetFlowGlass.Interop;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;

namespace NetFlowGlass.Views;

public partial class UpdateDialog : Window
{
    private readonly Action _requestCleanShutdownForUpdate;
    private readonly Action<UpdateCheckResult>? _onMandatoryDiscovered;
    private readonly Action? _onDownloadEndedWithoutExit;
    private readonly bool _wasOpenedAsMandatory;
    private readonly CancellationTokenSource _cts = new();
    private UpdateCheckResult? _checkResult;
    private bool _isMandatory;
    private bool _isDownloading;
    private bool _isClosed;
    private bool _allowExitShutdown;
    private bool _allowReplacementClose;
    private bool _mandatoryEscalationRaised;
    private bool _updateLaunched;

    public bool IsDownloading => _isDownloading;
    public bool IsMandatory => _isMandatory;

    public UpdateDialog(
        Action requestCleanShutdownForUpdate,
        UpdateCheckResult? preloadedResult = null,
        bool isMandatory = false,
        Action<UpdateCheckResult>? onMandatoryDiscovered = null,
        Action? onDownloadEndedWithoutExit = null)
    {
        InitializeComponent();
        _requestCleanShutdownForUpdate = requestCleanShutdownForUpdate;
        _onMandatoryDiscovered = onMandatoryDiscovered;
        _onDownloadEndedWithoutExit = onDownloadEndedWithoutExit;
        _wasOpenedAsMandatory = isMandatory;
        _checkResult = preloadedResult;
        _isMandatory = isMandatory || (preloadedResult?.IsMandatoryUpdate == true);

        VersionBadgeText.Text = UpdateService.CurrentDisplayVersion;
        VersionSubText.Text = $"当前版本：{UpdateService.CurrentDisplayVersion} · 更新将自动保留本地限速规则与历史流量";
        ApplyMandatoryChrome();

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        Loaded += OnLoadedAsync;
    }

    public void AllowCloseForReplacement() { _allowReplacementClose = true; }

    public void AllowCloseForShutdown()
    {
        _allowExitShutdown = true;
        try { _cts.Cancel(); } catch { }
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isClosed || _cts.IsCancellationRequested) return;
            if (_checkResult != null)
                RenderResult(_checkResult);
            else
                await RunCheckAsync();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ActionBtn.IsEnabled = true;
                VersionHeadlineText.Text = "检查更新时发生异常";
                VersionSubText.Text = ex.Message;
            }
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowExitShutdown)
        {
            base.OnClosing(e);
            return;
        }

        if (_isDownloading)
        {
            e.Cancel = true;
            return;
        }

        if (_allowReplacementClose)
        {
            base.OnClosing(e);
            return;
        }

        if (_isMandatory && !_updateLaunched)
        {
            e.Cancel = true;
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        try { _cts.Cancel(); } catch { }
        try { _cts.Dispose(); } catch { }
        base.OnClosed(e);
    }

    private void ApplyMandatoryChrome()
    {
        if (_isMandatory)
        {
            TopCloseBtn.Visibility = Visibility.Collapsed;
            CloseBtn.Content = "退出程序";
        }
        else
        {
            TopCloseBtn.Visibility = Visibility.Visible;
            CloseBtn.Content = "关闭";
        }
    }

    private async Task RunCheckAsync()
    {
        if (_isClosed || _cts.IsCancellationRequested) return;

        ActionBtn.IsEnabled = false;
        VersionBadgeText.Text = UpdateService.CurrentDisplayVersion;
        VersionHeadlineText.Text = "正在连接 GitHub 检查最新版本...";
        VersionSubText.Text = $"当前版本：{UpdateService.CurrentDisplayVersion} · 更新自动保留全部限速规则与历史流量";
        NotesList.ItemsSource = new[] { "正在读取云端版本说明，请稍候..." };

        var res = await UpdateService.CheckForUpdateAsync(_cts.Token);
        if (_isClosed || _cts.IsCancellationRequested) return;

        _checkResult = res;
        RenderResult(res);
    }

    private void RenderResult(UpdateCheckResult res)
    {
        if (_isClosed) return;

        if (res.IsMandatoryUpdate)
        {
            _isMandatory = true;
        }
        ApplyMandatoryChrome();

        ActionBtn.IsEnabled = true;

        if (!res.Success || res.Manifest == null)
        {
            HeaderTitleText.Text = _isMandatory ? "必须更新" : "在线版本检查";
            VersionHeadlineText.Text = _isMandatory
                ? "重要升级 · 需更新后继续使用"
                : "暂时无法连接到更新服务器";
            VersionSubText.Text = res.ErrorMessage;
            VersionBadgeText.Text = UpdateService.CurrentDisplayVersion;
            NotesList.ItemsSource = new[]
            {
                "请检查当前网络或代理连接后点击下方「重新检查」。"
            };
            ActionBtn.Content = "重新检查";
            return;
        }

        var m = res.Manifest;
        string remoteDisp = string.IsNullOrWhiteSpace(m.DisplayVersion) ? $"v{m.Version}" : m.DisplayVersion;
        VersionBadgeText.Text = remoteDisp;

        NotesList.ItemsSource = m.Notes is { Count: > 0 }
            ? m.Notes
            : new List<string> { "常规稳定性优化与细节体验改进。" };

        if (res.HasUpdate)
        {
            if (_isMandatory)
            {
                HeaderTitleText.Text = $"必须更新 · {remoteDisp}";
                VersionHeadlineText.Text = "重要升级 · 需更新后继续使用";
            }
            else
            {
                HeaderTitleText.Text = $"发现新版本 {remoteDisp}";
                VersionHeadlineText.Text = $"新版本 {remoteDisp} 已发布，可一键在线升级";
            }

            VersionSubText.Text = $"当前版本：{UpdateService.CurrentDisplayVersion}  →  最新版本：{remoteDisp} {(string.IsNullOrEmpty(m.PublishedAt) ? "" : $"({m.PublishedAt})")}";
            ActionBtn.Content = "立即更新并重启";
        }
        else
        {
            HeaderTitleText.Text = _isMandatory ? "必须更新" : "在线版本检查";
            VersionHeadlineText.Text = $"当前已是最新版本（{UpdateService.CurrentDisplayVersion}）";
            VersionSubText.Text = string.IsNullOrEmpty(m.PublishedAt)
                ? "所有限速规则与历史流量数据均保存在本地"
                : $"最近发布日期：{m.PublishedAt} · 本地限速规则与历史数据安全保存";
            ActionBtn.Content = "重新检查";
        }

        if (res.IsMandatoryUpdate &&
            !_wasOpenedAsMandatory &&
            !_mandatoryEscalationRaised &&
            _onMandatoryDiscovered != null)
        {
            _mandatoryEscalationRaised = true;
            _onMandatoryDiscovered(res);
        }
    }

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading || _isClosed || _cts.IsCancellationRequested) return;

        try
        {
            if (_checkResult == null || !_checkResult.Success || !_checkResult.HasUpdate || _checkResult.Manifest == null)
            {
                await RunCheckAsync();
                return;
            }

            _isDownloading = true;
            ActionBtn.IsEnabled = false;
            CloseBtn.IsEnabled = false;
            TopCloseBtn.IsEnabled = false;
            ProgressPanel.Visibility = Visibility.Visible;
            DownloadBar.Value = 0;
            ProgressPercentText.Text = "0%";
            ProgressStatusText.Text = "正在下载并校验新版安装包...";

            var progress = new Progress<double>(pct =>
            {
                if (_isClosed || _allowExitShutdown) return;
                try
                {
                    if (_cts.IsCancellationRequested) return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                DownloadBar.Value = pct;
                ProgressPercentText.Text = $"{pct:F0}%";
            });

            var (ok, scriptPath, err) = await UpdateService.DownloadAndStageUpdateAsync(_checkResult.Manifest, progress, _cts.Token);
            if (_isClosed || _cts.IsCancellationRequested) return;

            if (!ok)
            {
                RestoreButtonsAfterFailure("更新失败");
                GlassMessageDialog.ShowInfo(this, "在线更新失败", err);
                if (!_isClosed && !_allowExitShutdown)
                    _onDownloadEndedWithoutExit?.Invoke();
                return;
            }

            ProgressStatusText.Text = "校验通过，正在自动替换并重启流量监控...";
            bool launched = UpdateService.LaunchStagedUpdaterScript(scriptPath);
            if (!launched)
            {
                RestoreButtonsAfterFailure("启动更新程序失败");
                GlassMessageDialog.ShowInfo(this, "在线更新失败", "更新包校验通过，但无法启动自动替换脚本，请稍后重试。");
                if (!_isClosed && !_allowExitShutdown)
                    _onDownloadEndedWithoutExit?.Invoke();
                return;
            }

            _isDownloading = false;
            _updateLaunched = true;
            _requestCleanShutdownForUpdate();
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
                RestoreButtonsAfterFailure("已取消更新");
            if (!_isClosed && !_allowExitShutdown)
                _onDownloadEndedWithoutExit?.Invoke();
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                RestoreButtonsAfterFailure("更新失败");
                GlassMessageDialog.ShowInfo(this, "在线更新失败", ex.Message);
                if (!_isClosed && !_allowExitShutdown)
                    _onDownloadEndedWithoutExit?.Invoke();
            }
        }
    }

    private void RestoreButtonsAfterFailure(string statusText)
    {
        _isDownloading = false;
        ActionBtn.IsEnabled = true;
        CloseBtn.IsEnabled = true;
        TopCloseBtn.IsEnabled = !_isMandatory;
        ProgressStatusText.Text = statusText;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading || _isClosed) return;

        if (_isMandatory)
        {
            if (GlassMessageDialog.ShowConfirm(
                this,
                "退出程序",
                "检测到必须安装的重要更新，不更新将无法继续使用。确定立即退出流量监控吗？",
                "退出程序",
                "继续更新"))
            {
                _allowExitShutdown = true;
                _requestCleanShutdownForUpdate();
            }
            return;
        }

        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e);
}
