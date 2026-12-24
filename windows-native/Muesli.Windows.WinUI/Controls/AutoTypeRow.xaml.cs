using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class AutoTypeRow : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry), typeof(WinUiTimelineEntry), typeof(AutoTypeRow), new PropertyMetadata(null));

    public AutoTypeRow()
    {
        InitializeComponent();
        _ = new RowActionReveal(this, Actions);
    }

    public WinUiTimelineEntry? Entry
    {
        get => (WinUiTimelineEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Entry is not { } entry) return;
        try { await App.Clipboard.SetTextAsync(entry.Title); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await App.Dialogs.ShowWarningAsync(WinUiClipboardService.DescribeFailure(exception), "Could not copy the sentences");
        }
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Entry?.AutoType is not { } session) return;
        try { App.Library.DeleteAutoTypeSession(session.Id); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await App.Dialogs.ShowWarningAsync(exception.Message, "Could not remove the AutoType entry");
        }
    }
}
