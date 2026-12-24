using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SearchPage : Page
{
    private const string ShellSearchBox = "HistorySearchBox";
    private UIElement? _shell;

    public SearchPageViewModel ViewModel { get; } = new(App.Library, App.Clipboard, includesAutoType: App.CotypistHistory is not null);

    public SearchPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, args) =>
        {
            switch (args.PropertyName)
            {
                case nameof(ViewModel.SelectedResult) when ViewModel.SelectedResult is { } result:
                    ResultList.ScrollIntoView(result);
                    break;
                case nameof(ViewModel.HighlightedPerson) when ViewModel.HighlightedPerson is { } person:
                    PeopleList.ScrollIntoView(person);
                    break;
            }
        };
        var activity = new LibraryActivityWatcher(App.Library, App.Dictation, App.Meetings, App.UiDispatcher, ViewModel.Reload);
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout();
            activity.Start();
            _shell = XamlRoot.Content;
            _shell.PreviewKeyDown += Shell_PreviewKeyDown;
        };
        Unloaded += (_, _) =>
        {
            activity.Stop();
            if (_shell is not null) _shell.PreviewKeyDown -= Shell_PreviewKeyDown;
            _shell = null;
        };
        SizeChanged += (_, _) => ApplyResponsiveLayout();
    }

    private static MainPage? Shell => (App.Window as MainWindow)?.ShellPage;

    public static Visibility ShownWhen(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility HiddenWhen(bool value) => ShownWhen(!value);

    public static Visibility ShownWhenWritten(string? text) => ShownWhen(!string.IsNullOrEmpty(text));

    public static string SelectionStatus(bool isSelected) => isSelected ? "Selected" : "";

    public static string KindGlyph(LibrarySearchKind kind) => kind switch
    {
        LibrarySearchKind.Meeting => "\uE716",
        LibrarySearchKind.Command => "\uE8B0",
        LibrarySearchKind.AutoType => "\uE8AC",
        LibrarySearchKind.Chat => "\uE8F2",
        _ => ""
    };

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        SetQuery(e.Parameter as string);
    }

    public void SetQuery(string? query) => ViewModel.Search(query);

    private void Clear_Click(object sender, RoutedEventArgs e) => Shell?.ClearSearch();

    private void Kind_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SearchKindFilter filter }) return;
        ViewModel.Choose(filter);
        SyncSearchBox();
    }

    private void OpenPerson(MeetingPerson? person)
    {
        ViewModel.OpenPerson(person);
        SyncSearchBox();
    }

    private void SyncSearchBox() => Shell?.ShowSearchText(ViewModel.Query);

    private void Result_ItemClick(object sender, ItemClickEventArgs e)
    {
        Open(e.ClickedItem as SearchResultItem);
        if (ViewModel.HasPreview) BackToResultsButton.Focus(FocusState.Programmatic);
    }

    private void Person_ItemClick(object sender, ItemClickEventArgs e)
    {
        OpenPerson(e.ClickedItem as MeetingPerson);
        FocusSelection();
    }

    private void StepBack_Click(object sender, RoutedEventArgs e)
    {
        StepBack();
        FocusSelection();
    }

    private void OpenInDictations_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.PreviewResult is not { } item) return;
        var frame = Frame;
        Shell?.SyncRailSelection("dictations");
        frame.Navigate(typeof(DictationsPage), item.Id);
    }

    private void Shell_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is not TextBox box || AutomationProperties.GetAutomationId(box) != ShellSearchBox) return;
        switch (e.Key)
        {
            case VirtualKey.Down when !ViewModel.HasPreview:
                ViewModel.MoveSelection(1);
                break;
            case VirtualKey.Up when !ViewModel.HasPreview:
                ViewModel.MoveSelection(-1);
                break;
            case VirtualKey.Enter when !ViewModel.HasPreview:
                OpenSelection();
                break;
            case VirtualKey.Escape:
                StepBack();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        var leaves = !ViewModel.HasPreview && !ViewModel.HasSelectedPerson;
        StepBack();
        if (!leaves) FocusSelection();
    }

    private async void FocusSelection()
    {
        while (ViewModel.IsSearching) await ViewModel.Completion;
        if (!IsLoaded) return;
        UpdateLayout();
        var list = ViewModel.ShowPeople ? PeopleList : ResultList;
        ((list.SelectedItem is { } item ? list.ContainerFromItem(item) as Control : null) ?? list).Focus(FocusState.Programmatic);
    }

    private void StepBack()
    {
        if (ViewModel.HasPreview) ViewModel.ClosePreview();
        else if (ViewModel.HasSelectedPerson)
        {
            ViewModel.ClosePerson();
            SyncSearchBox();
        }
        else Shell?.ClearSearch();
    }

    private async void OpenSelection()
    {
        while (ViewModel.IsSearching) await ViewModel.Completion;
        if (!IsLoaded) return;
        if (ViewModel.ShowPeople) OpenPerson(ViewModel.HighlightedPerson);
        else if (ViewModel.ShowResults) Open(ViewModel.SelectedResult);
    }

    private void Open(SearchResultItem? item)
    {
        if (item is null) return;
        switch (item.Kind)
        {
            case LibrarySearchKind.Meeting:
                OpenMeeting(item.Id);
                break;
            case LibrarySearchKind.Chat:
                OpenChat(item.Id);
                break;
            default:
                ViewModel.ShowPreview(item);
                break;
        }
    }

    private void OpenMeeting(string id)
    {
        if (!ViewModel.HasMeeting(id))
        {
            ViewModel.ReportMissing();
            return;
        }

        var history = Frame.BackStack;
        Shell?.OpenMeeting(id);
        if (history.LastOrDefault()?.SourcePageType != typeof(SearchPage)) return;
        history[^1] = new PageStackEntry(typeof(MeetingsPage), "meetings", null);
    }

    private void OpenChat(string id)
    {
        if (App.MeetingChat is not { } chat || !Guid.TryParse(id, out var session) || chat.Sessions.All(item => item.Id != session))
        {
            ViewModel.ReportMissing();
            return;
        }

        chat.SelectChat(session);
        Shell?.OpenChat();
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var list = (ListView)sender;
        foreach (var item in e.RemovedItems) ShowReturnGlyph(list.ContainerFromItem(item) as SelectorItem, false);
        foreach (var item in e.AddedItems) ShowReturnGlyph(list.ContainerFromItem(item) as SelectorItem, true);
    }

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        AutomationProperties.SetName(args.ItemContainer, args.Item switch
        {
            SearchResultItem result => result.AccessibleName,
            MeetingPerson person => string.Join(", ", new[] { person.Name, person.Email }.Where(part => !string.IsNullOrEmpty(part))),
            _ => ""
        });
        ShowReturnGlyph(args.ItemContainer, ReferenceEquals(args.Item, sender.SelectedItem));
    }

    private static void ShowReturnGlyph(SelectorItem? container, bool isSelected)
    {
        if ((container?.ContentTemplateRoot as FrameworkElement)?.FindName("ReturnGlyph") is UIElement glyph) glyph.Opacity = isSelected ? 1 : 0;
    }

    private void ApplyResponsiveLayout() => PageRoot.Padding = MuesliPageMetrics.ContentPadding(ActualWidth);
}
