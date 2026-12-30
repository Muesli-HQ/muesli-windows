using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Muesli.Windows.WinUI.Services;

/// <summary>
/// Points out one control on a page after the user asked chat for it. The control is never operated, and it does
/// not get the keyboard: somebody still typing a message must not change a key, a path or a switch.
/// </summary>
internal static class ControlPointer
{
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(5);

    /// <returns>False when the control is not on screen, so nobody is told that it is.</returns>
    public static async Task<bool> ShowAsync(Page page, string automationId, CancellationToken cancellationToken)
    {
        if (!page.IsLoaded && !await LoadedAsync(page, cancellationToken)) return false;
        // The page's own first layout and section choice come before this.
        await IdleAsync(page.DispatcherQueue);
        cancellationToken.ThrowIfCancellationRequested();
        page.UpdateLayout();
        if (page.Content is not Panel root || Descendants(page).OfType<FrameworkElement>().FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == automationId) is not { } control
            || !page.IsLoaded || control.ActualHeight <= 0 || !IsShown(control, page)) return false;

        control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.4 });
        var tip = new TeachingTip
        {
            Target = control, Title = AutomationProperties.GetName(control) is { Length: > 0 } name ? name : "This setting",
            Subtitle = "You asked Chat for this setting. Only you can change it here.", PreferredPlacement = TeachingTipPlacementMode.Auto
        };
        void Remove() => root.Children.Remove(tip);
        void Left(object sender, RoutedEventArgs args) => tip.IsOpen = false;
        tip.Closed += (_, _) =>
        {
            page.Unloaded -= Left;
            Remove();
        };
        page.Unloaded += Left;
        root.Children.Add(tip);
        tip.IsOpen = true;
        return true;
    }

    private static bool IsShown(DependencyObject control, DependencyObject page)
    {
        for (var item = control; item is not null && item != page; item = VisualTreeHelper.GetParent(item))
            if (item is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static async Task<bool> LoadedAsync(Page page, CancellationToken cancellationToken)
    {
        var loaded = new TaskCompletionSource();
        void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
        page.Loaded += OnLoaded;
        try
        {
            await loaded.Task.WaitAsync(LoadTimeout, cancellationToken);
            return true;
        }
        catch (TimeoutException) { return false; }
        finally { page.Loaded -= OnLoaded; }
    }

    private static Task IdleAsync(DispatcherQueue queue)
    {
        var idle = new TaskCompletionSource();
        if (!queue.TryEnqueue(DispatcherQueuePriority.Low, () => idle.TrySetResult())) idle.TrySetResult();
        return idle.Task;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }
}
