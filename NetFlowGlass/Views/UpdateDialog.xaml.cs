using System.Windows;
using NetFlowGlass.Interop;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;

namespace NetFlowGlass.Views;

public partial class UpdateDialog : Window
{
    private readonly Action _requestCleanShutdownForUpdate;
    private UpdateCheckResult? _checkResult;
    private bool _isDownloading;

    public UpdateDialog(Action requestCleanShutdownForUpdate, UpdateCheckResult? preloadedResult = null)
    {
        InitializeComponent();
        _requestCleanShutdownForUpdate = requestCleanShutdownForUpdate;
        _checkResult = preloadedResult;

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        Loaded += async (_, _) =>
        {
            if (_checkResult != null)
                RenderResult(_checkResult);
            else
                await RunCheckAsync();
        };
    }

    private async Task RunCheckAsync()
    {
        ActionBtn.IsEnabled = false;
        VersionHeadlineText.Text = "正在连接 GitHub 检查最新版本...";
        VersionSubText.Text = $"当前版本：{UpdateService.CurrentDisplayVersion} · 更新自动保留全部限速规则与历史流量";
        NotesList.ItemsSource = new[] { "正在读取云端版本说明，请稍候..." };

        var res = await UpdateService.CheckForUpdateAsync();
        _checkResult = res;
        RenderResult(res);
    }

    private void RenderResult(UpdateCheckResult res)
    {
        ActionBtn.IsEnabled = true;

        if (!res.Success || res.Manifest == null)
        {
            VersionHeadlineText.Text = "暂时无法连接到更新服务器";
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

        NotesList.ItemsSource = m.Notes.Count > 0
            ? m.Notes
            : new List<string> { "常规稳定性优化与细节体验改进。" };

        if (res.HasUpdate)
        {
            HeaderTitleText.Text = $"发现新版本 {remoteDisp}";
            VersionHeadlineText.Text = $"新版本 {remoteDisp} 已发布，可一键在线升级";
            VersionSubText.Text = $"当前版本：{UpdateService.CurrentDisplayVersion}  →  最新版本：{remoteDisp} {(string.IsNullOrEmpty(m.PublishedAt) ? "" : $"({m.PublishedAt})")}";
            ActionBtn.Content = "立即更新并重启";
        }
        else
        {
            HeaderTitleText.Text = "在线版本检查";
            VersionHeadlineText.Text = $"当前已是最新版本（{UpdateService.CurrentDisplayVersion}）";
            VersionSubText.Text = string.IsNullOrEmpty(m.PublishedAt)
                ? "所有限速规则与历史流量数据均保存在本地"
                : $"最近发布日期：{m.PublishedAt} · 本地限速规则与历史数据安全保存";
            ActionBtn.Content = "重新检查";
        }
    }

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;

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
        ProgressStatusText.Text = "正在下载并校验新版安装包...";

        var progress = new Progress<double>(pct =>
        {
            DownloadBar.Value = pct;
            ProgressPercentText.Text = $"{pct:F0}%";
        });

        var (ok, scriptPath, err) = await UpdateService.DownloadAndStageUpdateAsync(_checkResult.Manifest, progress);
        if (!ok)
        {
            _isDownloading = false;
            ActionBtn.IsEnabled = true;
            CloseBtn.IsEnabled = true;
            TopCloseBtn.IsEnabled = true;
            ProgressStatusText.Text = "更新失败";
            GlassMessageDialog.ShowInfo(this, "在线更新失败", err);
            return;
        }

        ProgressStatusText.Text = "校验通过，正在自动替换并重启流量监控...";
        UpdateService.LaunchStagedUpdaterScript(scriptPath);
        _requestCleanShutdownForUpdate();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e);
}
