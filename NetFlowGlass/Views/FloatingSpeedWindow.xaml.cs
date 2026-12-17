using System.Windows;
using System.Windows.Input;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Themes;

namespace NetFlowGlass.Views;

public partial class FloatingSpeedWindow : Window
{
    private readonly ConfigAndHistoryStore _store;
    private readonly Action _showMainCallback;
    private readonly Action _toggleThemeCallback;

    public FloatingSpeedWindow(ConfigAndHistoryStore store, Action showMainCallback, Action toggleThemeCallback)
    {
        InitializeComponent();
        _store = store;
        _showMainCallback = showMainCallback;
        _toggleThemeCallback = toggleThemeCallback;

        var s = _store.GetSettings();
        if (s.FloatingLeft >= 0 && s.FloatingTop >= 0 &&
            s.FloatingLeft < SystemParameters.VirtualScreenWidth - 60 &&
            s.FloatingTop < SystemParameters.VirtualScreenHeight - 30)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = s.FloatingLeft;
            Top = s.FloatingTop;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = SystemParameters.WorkArea.Right - Width - 24;
            Top = SystemParameters.WorkArea.Bottom - Height - 24;
        }

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark, smallCorners: true);
    }

    public void UpdateSpeeds(long downBps, long upBps)
    {
        DownText.Text = $"↓ {FormatUtils.FormatSpeed(downBps)}";
        UpText.Text = $"↑ {FormatUtils.FormatSpeed(upBps)}";
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
                _store.UpdateSettings(s =>
                {
                    s.FloatingLeft = Left;
                    s.FloatingTop = Top;
                });
            }
            catch
            {
                // Ignore rapid drag cancel
            }
        }
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _showMainCallback();
    }

    private void OpenMain_Click(object sender, RoutedEventArgs e) => _showMainCallback();

    private void ToggleTheme_Click(object sender, RoutedEventArgs e) => _toggleThemeCallback();

    private void HideWidget_Click(object sender, RoutedEventArgs e)
    {
        _store.UpdateSettings(s => s.ShowFloatingWidget = false);
        Hide();
    }
}
