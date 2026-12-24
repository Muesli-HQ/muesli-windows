using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatScopeDialog : ContentDialog
{
    private const int DefaultDays = 6;

    private enum Mode { SavedHistory, AllMeetings, Folder, Meetings }

    private readonly IReadOnlyList<PersistedMeetingFolder> _folders;
    private readonly IReadOnlyList<MeetingChatSourceChoice> _meetings;
    private readonly HashSet<string> _selected = [];
    private readonly DateTimeOffset _earliest;
    private readonly DateTimeOffset _latest;
    private bool _isFilling;

    public MeetingChatScopeDialog(MeetingChatScope scope, IEnumerable<PersistedMeetingFolder> folders, IReadOnlyList<MeetingChatSourceChoice> meetings)
    {
        InitializeComponent();
        _folders = folders.ToList();
        _meetings = meetings;
        (_earliest, _latest) = MeetingChatScopePresentation.DateBounds(meetings, DateTimeOffset.Now);
        if (scope.Selection.Kind == MeetingChatSelectionKind.Meetings) _selected.UnionWith(scope.Selection.Ids);

        FolderBox.ItemsSource = _folders;
        FolderBox.SelectedItem = _folders.FirstOrDefault(folder => folder.Id == scope.Selection.FolderId);
        FromPicker.MinDate = ThroughPicker.MinDate = _earliest;
        FromPicker.MaxDate = ThroughPicker.MaxDate = _latest;
        ThroughPicker.Date = Bounded(scope.EndDateExclusive?.AddSeconds(-1) ?? _latest);
        FromPicker.Date = Bounded(scope.StartDate ?? _latest.AddDays(-DefaultDays));
        DatesBox.IsChecked = scope.StartDate is not null || scope.EndDateExclusive is not null;
        ModeBar.SelectedItem = ModeBar.Items[(int)ModeOf(scope)];
        FillMeetings();
        Refresh();
    }

    public MeetingChatScope? ChosenScope { get; private set; }

    public static string DateLabel(DateTimeOffset date) => MeetingChatFormat.AbbreviatedDateTime(date);

    private Mode CurrentMode => (Mode)Math.Max(0, ModeBar.Items.IndexOf(ModeBar.SelectedItem));

    private static Mode ModeOf(MeetingChatScope scope) => scope.Selection.Kind switch
    {
        MeetingChatSelectionKind.Folder => Mode.Folder,
        MeetingChatSelectionKind.Meetings => Mode.Meetings,
        _ => scope.IncludesDictations ? Mode.SavedHistory : Mode.AllMeetings
    };

    private DateTimeOffset Bounded(DateTimeOffset date) => date < _earliest ? _earliest : date > _latest ? _latest : date;

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Refresh()
    {
        if (ModeDetail is null || DatesPanel is null) return;
        var mode = CurrentMode;
        ModeDetail.Text = mode switch
        {
            Mode.SavedHistory => "Every saved meeting and your saved dictations.",
            Mode.AllMeetings => "Every saved meeting. Dictations are not searched.",
            Mode.Folder => "This folder only; subfolders are excluded.",
            _ => "Only the meetings you pick."
        };
        FolderBox.Visibility = Shown(mode == Mode.Folder);
        MeetingsPanel.Visibility = Shown(mode == Mode.Meetings);
        DatesPanel.Visibility = Shown(DatesBox.IsChecked == true);
        SelectedText.Text = _selected.Count == 0 ? "No meetings selected" : $"{_selected.Count} selected";
        ClearButton.Visibility = Shown(_selected.Count > 0);
        IsPrimaryButtonEnabled = mode switch
        {
            Mode.Folder => FolderBox.SelectedItem is not null,
            Mode.Meetings => _selected.Count > 0,
            _ => true
        };
    }

    private void FillMeetings()
    {
        var query = FilterBox.Text.Trim();
        var shown = query.Length == 0 ? _meetings : _meetings.Where(meeting => meeting.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _isFilling = true;
        MeetingList.ItemsSource = shown;
        foreach (var meeting in shown.Where(meeting => _selected.Contains(meeting.Id))) MeetingList.SelectedItems.Add(meeting);
        _isFilling = false;
        NoMeetings.Text = _meetings.Count == 0 ? "No saved meetings yet" : "No meetings match";
        NoMeetings.Visibility = Shown(shown.Count == 0);
    }

    private void MeetingList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is MeetingChatSourceChoice meeting) AutomationProperties.SetName(args.ItemContainer, $"{meeting.Title}, {DateLabel(meeting.StartDate)}");
    }

    private void MeetingList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isFilling) return;
        foreach (var meeting in e.RemovedItems.OfType<MeetingChatSourceChoice>()) _selected.Remove(meeting.Id);
        foreach (var meeting in e.AddedItems.OfType<MeetingChatSourceChoice>()) _selected.Add(meeting.Id);
        Refresh();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        DatesBox.IsChecked = false;
        FillMeetings();
        Refresh();
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => FillMeetings();

    private void ModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => Refresh();

    private void FolderBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => Refresh();

    private void DatesBox_Changed(object sender, RoutedEventArgs e) => Refresh();

    private void FromPicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (args.NewDate is { } from && ThroughPicker.Date is { } through && through.Date < from.Date) ThroughPicker.Date = from;
    }

    private void ThroughPicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (args.NewDate is { } through && FromPicker.Date is { } from && from.Date > through.Date) FromPicker.Date = through;
    }

    private void Apply_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var isDated = DatesBox.IsChecked == true;
        var scope = CurrentMode switch
        {
            Mode.SavedHistory => MeetingChatScope.SavedHistory,
            Mode.AllMeetings => MeetingChatScope.All,
            Mode.Folder => new MeetingChatScope(MeetingChatSelection.Folder(((PersistedMeetingFolder)FolderBox.SelectedItem).Id)),
            _ => new MeetingChatScope(MeetingChatSelection.Meetings(_selected.Order(StringComparer.Ordinal)))
        };
        ChosenScope = scope with
        {
            StartDate = isDated ? Midnight(FromPicker.Date, 0) : null,
            EndDateExclusive = isDated ? Midnight(ThroughPicker.Date, 1) : null
        };
    }

    private static DateTimeOffset? Midnight(DateTimeOffset? date, int addedDays) =>
        date is { } value ? new DateTimeOffset(value.Date.AddDays(addedDays)) : null;
}
