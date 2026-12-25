using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class FailedDictationsCard : UserControl
{
    public FailedDictationsViewModel ViewModel { get; } = new(App.Dictation, App.Dialogs, App.Clipboard, App.UiDispatcher);

    public FailedDictationsCard()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, _) => ShowWhenNeeded();
        ShowWhenNeeded();
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) ViewModel.Dispose();
        };
    }

    private void ShowWhenNeeded() => Visibility = ViewModel.HasItems ? Visibility.Visible : Visibility.Collapsed;

    private void Toggle_Click(object sender, RoutedEventArgs e) => ViewModel.ToggleCommand.Execute(Row(sender));

    private void Retry_Click(object sender, RoutedEventArgs e) => ViewModel.RetryCommand.Execute(Row(sender));

    private void CancelRetry_Click(object sender, RoutedEventArgs e) => ViewModel.CancelRetryCommand.Execute(null);

    private void Discard_Click(object sender, RoutedEventArgs e) => ViewModel.DiscardCommand.Execute(Row(sender));

    private void ShowInFolder_Click(object sender, RoutedEventArgs e) => ViewModel.ShowInFolderCommand.Execute(Row(sender));

    private void CopyTranscript_Click(object sender, RoutedEventArgs e) => ViewModel.CopyTranscriptCommand.Execute(Row(sender));

    private static FailedDictationRow? Row(object sender) => (sender as FrameworkElement)?.DataContext as FailedDictationRow;
}
