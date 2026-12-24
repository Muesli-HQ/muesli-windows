using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Muesli.Windows.WinUI.Services;

internal static class DialogTurn
{
    private static readonly SemaphoreSlim Turn = new(1, 1);

    internal static async Task<ContentDialogResult> ShowInTurnAsync(
        this ContentDialog dialog,
        CancellationToken cancellationToken = default)
    {
        await Turn.WaitAsync(cancellationToken);
        try
        {
            KeepEnterOnAPlainCancel(dialog);
            return await dialog.ShowAsync();
        }
        finally
        {
            Turn.Release();
        }
    }

    private static void KeepEnterOnAPlainCancel(ContentDialog dialog)
    {
        if (dialog.DefaultButton != ContentDialogButton.Close || string.IsNullOrEmpty(dialog.PrimaryButtonText)) return;
        dialog.DefaultButton = ContentDialogButton.None;
        dialog.Opened += (_, _) => (Named(dialog, "CloseButton") as Control)?.Focus(FocusState.Programmatic);
    }

    private static FrameworkElement? Named(DependencyObject parent, string name)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (Named(child, name) is { } found) return found;
        }

        return null;
    }
}
