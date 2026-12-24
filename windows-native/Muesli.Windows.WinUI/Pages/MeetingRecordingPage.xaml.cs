using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Controls;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingRecordingPage : Page
{
    private const double StackedHeaderWidth = 860;
    private const double NotesHeightWithPreviousNotes = 260;

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _notesFocused;
    private bool _pickingScreen;

    public MeetingRecordingViewModel ViewModel { get; } = new(
        MeetingLiveSurfaces.Current,
        App.UiDispatcher,
        App.ShowLiveTranscript);

    public MeetingRecordingPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.ShowLiveTab)) SelectTab();
            if (args.PropertyName is nameof(ViewModel.StatusLabel) or nameof(ViewModel.StartedAt)) UpdateClock();
            if (args.PropertyName == nameof(ViewModel.CanEditNotes)) FocusNotesOnce();
        };
        ViewModel.Meeting.Changed += OnMeetingChanged;
        ViewModel.Finished += OnFinished;
        App.ScreenRecording.Changed += OnScreenRecordingChanged;
        ActualThemeChanged += (_, _) => UpdateScreenRow();
        _clock.Tick += (_, _) => UpdateClock();
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            UpdateLiveFeed();
            UpdateScreenRow();
            UpdateClock();
            _clock.Start();
            FocusNotesOnce();
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
        Unloaded += (_, _) =>
        {
            _clock.Stop();
            ViewModel.Meeting.Changed -= OnMeetingChanged;
            ViewModel.Finished -= OnFinished;
            App.ScreenRecording.Changed -= OnScreenRecordingChanged;
            ViewModel.Dispose();
        };
    }

    public static Visibility Either(bool first, bool second) => first || second ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility NeitherRecordingNorPaused(bool recording, bool paused) =>
        recording || paused ? Visibility.Collapsed : Visibility.Visible;

    public static string RemoveLabel(string displayName) => $"Remove {displayName}";

    private void OnMeetingChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(UpdateLiveFeed);

    private void OnScreenRecordingChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(UpdateScreenRow);

    private void ApplyResponsiveLayout(double width)
    {
        ContentGrid.Padding = MuesliPageMetrics.ContentPadding(width);
        var stacked = width > 0 && width < StackedHeaderWidth;
        Grid.SetRow(RecordingControls, stacked ? 1 : 0);
        Grid.SetColumn(RecordingControls, stacked ? 0 : 1);
        Grid.SetColumnSpan(RecordingControls, stacked ? 2 : 1);
        RecordingControls.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        RecordingControls.Margin = stacked ? default : new Thickness(0, 6, 0, 0);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!ViewModel.IsActive) DispatcherQueue.TryEnqueue(() => Leave(null));
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack && Frame.BackStack[^1].SourcePageType == typeof(MeetingsPage)) Frame.GoBack();
        else Frame.Navigate(typeof(MeetingsPage));
    }

    private void OnFinished(object? sender, string? meetingId) => Leave(meetingId);

    private void Leave(string? meetingId)
    {
        if (Frame is null || !ReferenceEquals(Frame.Content, this)) return;
        if (meetingId is null) Frame.Navigate(typeof(MeetingsPage));
        else Frame.Navigate(typeof(MeetingDetailPage), meetingId);
        for (var index = Frame.BackStack.Count - 1; index >= 0; index--)
        {
            if (Frame.BackStack[index].SourcePageType == typeof(MeetingRecordingPage)) Frame.BackStack.RemoveAt(index);
        }
        if (meetingId is not null && (Frame.BackStack.Count == 0 || Frame.BackStack[^1].SourcePageType != typeof(MeetingsPage)))
        {
            Frame.BackStack.Add(new PageStackEntry(typeof(MeetingsPage), "meetings", null));
        }
    }

    private void UpdateClock()
    {
        var started = ViewModel.StartedAt;
        StartedLabel.Text = started == default ? "" : MeetingBrowser.Timestamp(started, System.Globalization.CultureInfo.CurrentCulture);
        var elapsed = ViewModel.ShowsTimer && started != default ? MeetingRecordingClock.Format(DateTime.Now - started) : null;
        ElapsedLabel.Text = elapsed ?? ViewModel.StatusLabel;
        AutomationProperties.SetName(ElapsedLabel, elapsed is null ? ViewModel.AccessibleStatus : $"{ViewModel.AccessibleStatus}, {elapsed}");
    }

    private void FocusNotesOnce()
    {
        if (_notesFocused || !IsLoaded || !ViewModel.CanEditNotes || !ViewModel.ShowsNotes) return;
        _notesFocused = true;
        DispatcherQueue.TryEnqueue(() => RecordingNotesEditor.Focus(FocusState.Programmatic));
    }

    private void Title_GotFocus(object sender, RoutedEventArgs e) => ShowTitleEditor(true);

    private void Title_LostFocus(object sender, RoutedEventArgs e)
    {
        ViewModel.RestoreEmptyTitle();
        ViewModel.CommitTitle();
        ShowTitleEditor(false);
    }

    private void ShowTitleEditor(bool editing)
    {
        TitleEditor.Opacity = editing ? 1 : 0;
        TitleText.Opacity = editing ? 0 : 1;
    }

    private void Title_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        e.Handled = true;
        RecordingNotesEditor.Focus(FocusState.Programmatic);
    }

    private void RecordingTab_Checked(object sender, RoutedEventArgs e)
    {
        if (RecordingLiveTab is null) return;
        ViewModel.ShowLiveTab = ReferenceEquals(sender, RecordingLiveTab);
        if (!ViewModel.ShowLiveTab) return;
        UpdateLiveFeed();
        LiveFeed.ShowLatest();
    }

    private void SelectTab()
    {
        RecordingLiveTab.IsChecked = ViewModel.ShowLiveTab;
        RecordingNotesTab.IsChecked = !ViewModel.ShowLiveTab;
    }

    private void UpdateLiveFeed()
    {
        var meeting = ViewModel.Meeting;
        LiveFeed.Update(meeting.LiveSnapshot, meeting.LiveTranscript, meeting.LiveTranscriptPrefix);
        LiveCopyButton.IsEnabled = LiveFeed.CopyText.Length > 0;
        ShowPreviousNotes(meeting.PreviousNotes);
    }

    private void ShowPreviousNotes(string notes)
    {
        if (PreviousNotes.Markdown == notes && PreviousNotes.Visibility == Visibility.Collapsed == string.IsNullOrWhiteSpace(notes)) return;
        PreviousNotes.Markdown = notes;
        var hasNotes = !string.IsNullOrWhiteSpace(notes);
        PreviousNotes.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
        PreviousNotesRow.Height = hasNotes ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        NotesRow.MaxHeight = hasNotes ? NotesHeightWithPreviousNotes : double.PositiveInfinity;
    }

    private async void CopyLive_Click(object sender, RoutedEventArgs e)
    {
        if (!await LiveTranscriptFeed.TryCopyAsync(LiveCopyButton, LiveFeed.CopyText)) return;
        LiveCopyIcon.Glyph = "\uE73E";
        LiveCopyText.Text = "Copied";
        await Task.Delay(LiveTranscriptFeed.CopiedFeedback);
        LiveCopyIcon.Glyph = "\uE8C8";
        LiveCopyText.Text = "Copy";
    }

    private void RecordingNotes_SelectionChanged(object sender, RoutedEventArgs e)
    {
        var hasSelection = RecordingNotesEditor.Document.Selection.Length != 0;
        NotesToolbar.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        NotesStatusBar.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FormatNotes_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string marker }) RecordingNotesEditor.Format(marker);
    }

    private void TemplateMenu_Opening(object sender, object e)
    {
        TemplateMenu.Items.Clear();
        var names = ViewModel.Meeting.TemplateNames;
        var builtIn = MeetingSummaryService.BuiltInTemplateNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var custom = names.Where(name => !builtIn.Contains(name)).ToList();
        AddTemplates(TemplateMenu.Items, names.Where(builtIn.Contains));
        if (custom.Count > 0)
        {
            TemplateMenu.Items.Add(new MenuFlyoutSeparator());
            AddTemplates(TemplateMenu.Items, custom);
        }
        TemplateMenu.Items.Add(new MenuFlyoutSeparator());
        var manage = new MenuFlyoutItem { Text = "Manage Templates…" };
        manage.Click += (_, _) => Frame.Navigate(typeof(MeetingTemplatesPage));
        TemplateMenu.Items.Add(manage);
    }

    private void AddTemplates(IList<MenuFlyoutItemBase> items, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = name,
                GroupName = "MeetingRecordingTemplate",
                IsChecked = string.Equals(name, ViewModel.TemplateName, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => ViewModel.SelectTemplate(name);
            items.Add(item);
        }
    }

    private void Details_Opening(object sender, object e)
    {
        ViewModel.LoadDetails();
        var screen = App.ScreenRecording;
        RecordScreenSection.Visibility = screen.IsRecording || !ViewModel.Meeting.CanRecordScreen ? Visibility.Collapsed : Visibility.Visible;
        RecordScreenButton.IsEnabled = ViewModel.CanRecordScreen && !screen.IsPreparing && !screen.IsFinalizing;
    }

    private void Details_Closed(object sender, object e) => PersonBox.Text = "";

    private void AddPerson_Click(object sender, RoutedEventArgs e) => AddPerson();

    private void PersonBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        AddPerson();
    }

    private void AddPerson()
    {
        var entry = PersonBox.Text.Trim();
        if (entry.Length > 0 && ViewModel.AddPerson(entry, entry.Contains('@') ? entry : null)) PersonBox.Text = "";
        PersonBox.Focus(FocusState.Programmatic);
    }

    private void RemovePerson_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) ViewModel.RemovePerson(id);
    }

    private async void RecordScreen_Click(object sender, RoutedEventArgs e)
    {
        DetailsFlyout.Hide();
        if (_pickingScreen) return;
        _pickingScreen = true;
        try { await RecordScreenAsync(); }
        catch (Exception exception) { await App.Dialogs.ShowWarningAsync(exception.Message, "Couldn't Record the Screen"); }
        finally { _pickingScreen = false; }
    }

    private async Task RecordScreenAsync()
    {
        if (!ViewModel.CanRecordScreen || App.Meetings.ActiveMeetingId is not { } meetingId) return;
        var picked = await MeetingScreenSourcePicker.PickAsync(XamlRoot, MeetingScreenSourcePicker.Sources());
        if (picked is not { } choice || App.Meetings.ActiveMeetingId != meetingId || !ViewModel.CanRecordScreen) return;
        if (choice.Source.CreateItem() is not { } item)
            throw new InvalidOperationException("That window or display is no longer available. Try Record Screen again.");
        App.Meetings.EnsureDraftSaved();
        await App.ScreenRecording.StartAsync(meetingId, App.Meetings.CaptureSessionId, App.Meetings.StartedAt, item, choice.Source.DisplayName);
        if (choice.Announce && App.ScreenRecording.RecordingMeetingId == meetingId) await App.ScreenRecording.PlayAnnouncementAsync();
    }

    private void UpdateScreenRow()
    {
        var screen = App.ScreenRecording;
        var meetingId = ViewModel.Meeting.MeetingId;
        var recording = screen.IsRecording && screen.RecordingMeetingId == meetingId;
        var working = screen.IsPreparing || screen.IsFinalizing;
        var message = screen.MessageMeetingId == meetingId ? screen.Message : null;
        var paused = screen.PauseState.IsPaused;
        ScreenRow.Visibility = meetingId is not null && (recording || working || !string.IsNullOrEmpty(message)) ? Visibility.Visible : Visibility.Collapsed;
        var status = screen.IsPreparing ? "Preparing screen recording…"
            : screen.IsFinalizing ? "Saving screen recording…"
            : !recording ? ""
            : paused ? $"Screen paused · {screen.SourceName}"
            : $"Recording screen · {screen.SourceName}";
        ScreenStatusText.Text = string.Join(". ", new[] { status, message }.Where(text => !string.IsNullOrEmpty(text)));
        ScreenStatusText.Foreground = ThemeBrushes.Get(recording && !paused && !working ? "MuesliDestructiveTextBrush" : "MuesliTextSecondaryBrush", ActualTheme);
        ScreenProgress.IsActive = working;
        ScreenRecordingDot.Visibility = recording && !working && !paused ? Visibility.Visible : Visibility.Collapsed;
        ScreenPausedDot.Visibility = recording && !working && paused ? Visibility.Visible : Visibility.Collapsed;
        ScreenPauseButton.Content = screen.PauseState.UserPaused ? "Resume screen" : "Pause screen";
        ScreenPauseButton.IsEnabled = !working && !screen.PauseState.MeetingPaused;
        ScreenPauseButton.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        ScreenStopButton.Content = recording ? "Stop screen" : "Dismiss";
        ScreenStopButton.IsEnabled = !screen.IsFinalizing;
        ScreenStopButton.Visibility = recording || !string.IsNullOrEmpty(message) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScreenPause_Click(object sender, RoutedEventArgs e)
    {
        App.ScreenRecording.ClearMessage();
        App.ScreenRecording.ToggleScreenPause();
    }

    private async void ScreenStop_Click(object sender, RoutedEventArgs e)
    {
        App.ScreenRecording.ClearMessage();
        if (App.ScreenRecording.IsRecording) await App.ScreenRecording.StopAsync();
    }
}

internal static class MeetingRecordingClock
{
    public static string Format(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        return elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes}:{elapsed.Seconds:00}";
    }
}
