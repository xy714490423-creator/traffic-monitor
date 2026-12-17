using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Themes;

namespace NetFlowGlass.Views;

public partial class EditSpeedLimitDialog : Window
{
    private readonly string _exeName;
    private readonly string _displayName;
    private readonly string _exePath;

    public SpeedLimitRule? ResultRule { get; private set; }
    public bool RequestRemove { get; private set; }

    public EditSpeedLimitDialog(
        string exeName,
        string displayName,
        string exePath,
        AppCategory category,
        ImageSource? icon,
        SpeedLimitRule? existingRule,
        bool focusDownload = false)
    {
        InitializeComponent();

        _exeName = exeName;
        _displayName = string.IsNullOrWhiteSpace(displayName) ? exeName : displayName;
        _exePath = exePath;

        AppIconImg.Source = icon;
        ExeNameText.Text = exeName;
        DescText.Text = string.IsNullOrWhiteSpace(exePath) ? _displayName : $"{_displayName}  ({exePath})";

        if (FormatUtils.IsCriticalSystemOrSecurityApp(exeName, category))
        {
            WarningBanner.Visibility = Visibility.Visible;
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            MatchByNameCheck.IsChecked = true;
            MatchByNameCheck.IsEnabled = false;
        }

        if (existingRule != null)
        {
            PopulateSpeedBox(existingRule.UploadLimitBytesPerSec, UploadInput, UploadUnitBox);
            PopulateSpeedBox(existingRule.DownloadLimitBytesPerSec, DownloadInput, DownloadUnitBox);
            MatchByNameCheck.IsChecked = existingRule.MatchByFileName || string.IsNullOrWhiteSpace(exePath);
            BlockAllCheck.IsChecked = existingRule.IsBlocked;
            ClearLimitBtn.Visibility = Visibility.Visible;
        }
        else
        {
            UploadInput.Text = "";
            DownloadInput.Text = "";
            ClearLimitBtn.Visibility = Visibility.Collapsed;
        }

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
        Loaded += (_, _) =>
        {
            if (focusDownload)
                DownloadInput.Focus();
            else
                UploadInput.Focus();
        };
    }

    private static void PopulateSpeedBox(long bytesPerSec, TextBox box, ComboBox unitBox)
    {
        if (bytesPerSec <= 0)
        {
            box.Text = "";
            unitBox.SelectedIndex = 0;
            return;
        }

        if (bytesPerSec >= 1024 * 1024 && bytesPerSec % (1024 * 1024) == 0)
        {
            box.Text = (bytesPerSec / (1024.0 * 1024.0)).ToString("0.##", CultureInfo.InvariantCulture);
            unitBox.SelectedIndex = 1;
        }
        else
        {
            box.Text = (bytesPerSec / 1024.0).ToString("0.#", CultureInfo.InvariantCulture);
            unitBox.SelectedIndex = 0;
        }
    }

    private static bool TryParseBytesPerSec(string raw, int unitIdx, out long bytesPerSec)
    {
        bytesPerSec = 0;
        string trimmed = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "无限制")
            return true;

        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
            !double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out val))
        {
            return false;
        }

        if (val <= 0)
        {
            bytesPerSec = 0;
            return true;
        }

        double mult = unitIdx == 1 ? (1024.0 * 1024.0) : 1024.0;
        bytesPerSec = (long)Math.Round(val * mult);
        return true;
    }

    private void QuickUploadPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr)
        {
            UploadUnitBox.SelectedIndex = 0;
            UploadInput.Text = tagStr == "0" ? "" : tagStr;
        }
    }

    private void ClearLimit_Click(object sender, RoutedEventArgs e)
    {
        RequestRemove = true;
        DialogResult = true;
        Close();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseBytesPerSec(UploadInput.Text, UploadUnitBox.SelectedIndex, out long upBps))
        {
            GlassMessageDialog.ShowInfo(this, "输入格式错误", "请输入有效的上传限速数值（例如 150）。");
            return;
        }
        if (!TryParseBytesPerSec(DownloadInput.Text, DownloadUnitBox.SelectedIndex, out long downBps))
        {
            GlassMessageDialog.ShowInfo(this, "输入格式错误", "请输入有效的下载限速数值（例如 500）。");
            return;
        }

        bool blocked = BlockAllCheck.IsChecked == true;
        bool byName = MatchByNameCheck.IsChecked == true || string.IsNullOrWhiteSpace(_exePath);

        if (upBps <= 0 && downBps <= 0 && !blocked)
        {
            RequestRemove = true;
            DialogResult = true;
            Close();
            return;
        }

        ResultRule = new SpeedLimitRule
        {
            Id = SpeedLimitRule.ComputeId(_exeName, _exePath, byName),
            ExeName = _exeName,
            DisplayName = _displayName,
            ExePath = _exePath,
            MatchByFileName = byName,
            DownloadLimitBytesPerSec = downBps,
            UploadLimitBytesPerSec = upBps,
            IsBlocked = blocked,
            Enabled = true,
        };

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e);
}
