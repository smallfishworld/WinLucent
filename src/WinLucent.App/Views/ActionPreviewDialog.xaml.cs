using System.Windows;
using WinLucent.Core.Journal;

namespace WinLucent.App.Views;

public partial class ActionPreviewDialog : Window
{
    public ActionPreviewDialog(ActionPreview preview)
    {
        InitializeComponent();
        DataContext = preview;
        ReversibleBadge.Text = preview.IsReversible ? "支持安全撤销" : "不可撤销";
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
