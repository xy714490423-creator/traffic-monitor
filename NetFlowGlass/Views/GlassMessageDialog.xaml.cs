using System.Windows;
using NetFlowGlass.Interop;
using NetFlowGlass.Themes;

namespace NetFlowGlass.Views;

public partial class GlassMessageDialog : Window
{
    public GlassMessageDialog(string title, string message, bool showCancel, string confirmText = "确定", string cancelText = "取消")
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyText.Text = message;
        ConfirmBtn.Content = confirmText;
        CancelBtn.Content = cancelText;
        CancelBtn.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;

        SourceInitialized += (_, _) => DwmBackdropHelper.ApplyFrostedGlass(this, ThemeManager.CurrentIsDark);
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => DwmBackdropHelper.HandleTitleBarDrag(this, e);

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    public static void ShowInfo(Window? owner, string title, string message)
    {
        var dlg = new GlassMessageDialog(title, message, showCancel: false);
        if (owner != null && owner.IsLoaded && owner.IsVisible)
            dlg.Owner = owner;
        dlg.ShowDialog();
    }

    public static bool ShowConfirm(Window? owner, string title, string message, string confirmText = "确定", string cancelText = "取消")
    {
        var dlg = new GlassMessageDialog(title, message, showCancel: true, confirmText, cancelText);
        if (owner != null && owner.IsLoaded && owner.IsVisible)
            dlg.Owner = owner;
        return dlg.ShowDialog() == true;
    }
}
