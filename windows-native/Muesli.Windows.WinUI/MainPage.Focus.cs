using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Muesli.Windows.WinUI;

public sealed partial class MainPage
{
    private bool _pageOwnsFocus;

    private void TrackFocusOwner()
    {
        ContentFrame.GotFocus += (_, _) => _pageOwnsFocus = true;
        ContentFrame.GettingFocus += (_, args) =>
        {
            if (_tourIndex >= 0) args.TryCancel();
        };
        foreach (var owner in new UIElement[] { Navigation, DockedChat, TourOverlay, TourInvitationOverlay })
            owner.GotFocus += (_, _) => _pageOwnsFocus = false;
        ContentFrame.LostFocus += (_, _) =>
        {
            if (!FrameHoldsFocus) ContentFrame.IsTabStop = false;
        };
    }

    private object? FocusedElement => XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot);

    private bool FrameHoldsFocus => ReferenceEquals(FocusedElement, ContentFrame);

    private void StartFocusOnPage() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (TourInvitationOverlay.Visibility == Visibility.Visible || HasFocusWithin(ContentFrame)) return;
        FocusPageWithoutRing();
    });

    internal void FocusPageWithoutRing()
    {
        ContentFrame.IsTabStop = true;
        ContentFrame.Focus(FocusState.Programmatic);
    }

    private void ContentFrame_Navigating(object sender, NavigatingCancelEventArgs e)
    {
        if (HasFocusWithin(ContentFrame) || (_pageOwnsFocus && !HasFocusWithin(ShellRoot))) KeepFocusOnPages();
    }

    private void KeepFocusOnPages()
    {
        var usesKeyboard = FocusedElement is Control { FocusState: FocusState.Keyboard };
        FocusPageWithoutRing();
        if (usesKeyboard) ContentFrame.Navigated += FocusFirstControlOnce;
    }

    private void FocusFirstControlOnce(object sender, NavigationEventArgs e)
    {
        ContentFrame.Navigated -= FocusFirstControlOnce;
        if (e.Content is not FrameworkElement page) return;
        page.Loaded += OnPageLoaded;

        void OnPageLoaded(object loaded, RoutedEventArgs args)
        {
            page.Loaded -= OnPageLoaded;
            if (FrameHoldsFocus) (FocusManager.FindFirstFocusableElement(page) as Control)?.Focus(FocusState.Keyboard);
        }
    }

    private void NameFrameAfterPage(object page) => AutomationProperties.SetName(ContentFrame, page switch
    {
        Pages.TimelinePage => "Timeline",
        Pages.DictationsPage => "Dictations",
        Pages.MeetingsPage => "Meetings",
        Pages.MeetingDetailPage => "Meeting",
        Pages.MeetingRecordingPage => "Meeting in progress",
        Pages.MeetingTemplatesPage => "Meeting templates",
        Pages.ChatPage => "Chat",
        Pages.DictionaryPage => "Vocabulary",
        Pages.ModelsPage => "Models",
        Pages.ShortcutsPage => "Shortcuts",
        Pages.SettingsPage => "Settings",
        Pages.CleanupPresetsPage => "Cleanup presets",
        Pages.InsightsPage => "Insights",
        Pages.SearchPage => "Search results",
        Pages.AboutPage => "About",
        _ => "Page"
    });
}
