using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.WinUI.Controls;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingDetailPage : Page
{
    private const double ShortPageHeight = 620;
    private const double StackedActionsWidth = 640;
    private const double StackedTabsWidth = 760;
    private const double WidePillsWidth = 900;
    private const double WidePillNameWidth = 170;
    private const double NarrowPillNameWidth = 100;
    private const double StackedActionsSpacing = 12;
    private const double StackedTabsSpacing = 8;
    private const double DocumentPlayerSpacing = 20;

    public MeetingDetailViewModel ViewModel { get; } = new(
        App.Library,
        App.Settings,
        App.Meetings,
        App.Clipboard,
        App.FilePickers,
        App.Dialogs,
        App.UiDispatcher);

    private string _meetingId = "";
    private bool _leaveWithoutSaving;

    public MeetingDetailPage()
    {
        InitializeComponent();
        SummaryView.SaveMarkdown = ViewModel.SaveChecklist;
        ViewModel.PropertyChanged += OnViewModelChanged;
        // A folder move or a delete changes what the shell rail's folder rows count. The rail
        // recomputes through the shared builder; this page never counts anything itself.
        ViewModel.LibraryChanged += OnLibraryChanged;
        // Deleting removes the whole page chrome, and with it the control that had focus, so
        // WinUI fell back to the first focusable element in the window — the sidebar's collapse
        // toggle. Put focus on the one action the page still offers instead.
        ViewModel.MeetingRemoved += OnMeetingRemoved;
        ViewModel.RecordingStarted += OnRecordingStarted;
        App.ScreenRecording.Changed += OnScreenRecordingChanged;
        App.Window.Activated += OnWindowActivated;
        App.Window.Closed += OnWindowClosed;
        Loaded += (_, _) =>
        {
            RenderVideo();
            ApplyLayout(ActualWidth);
            PlacePlayer();
            SyncTabs();
            UpdateStatusSeverity();
        };
        SizeChanged += (_, args) =>
        {
            ApplyLayout(args.NewSize.Width);
            PlacePlayer();
        };
        Unloaded += (_, _) =>
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRenderingFrame;
            ViewModel.LibraryChanged -= OnLibraryChanged;
            ViewModel.MeetingRemoved -= OnMeetingRemoved;
            ViewModel.RecordingStarted -= OnRecordingStarted;
            App.ScreenRecording.Changed -= OnScreenRecordingChanged;
            App.Window.Activated -= OnWindowActivated;
            App.Window.Closed -= OnWindowClosed;
            StopVideo();
            ViewModel.Dispose();
        };
    }

    private static Visibility Shown(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility ShowsEmail(string? email, string displayName) =>
        Shown(!string.IsNullOrEmpty(email) && email != displayName);

    public static Visibility ShowsText(string text) => Shown(text.Length > 0);

    public static string RemoveLabel(string displayName) => $"Remove {displayName}";

    public static string FolderGlyph(bool hasFolder) => hasFolder ? "\uE8D5" : "\uE8F4";

    public static string FolderHint(bool hasFolder) => hasFolder ? "Change folder" : "Add to folder";

    private Style FolderPillStyle(bool hasFolder) =>
        (Style)Resources[hasFolder ? "MeetingFolderPillStyle" : "MeetingAddFolderPillStyle"];

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ViewModel.IsStatusError) or nameof(ViewModel.IsStatusWarning) or nameof(ViewModel.IsStatusOpen):
                UpdateStatusSeverity();
                break;
            case nameof(ViewModel.HasRecording):
                RenderVideo();
                break;
            case nameof(ViewModel.IsPlaying):
                // Drive the playhead once per rendered frame, only while audio plays.
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRenderingFrame;
                if (ViewModel.IsPlaying) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRenderingFrame;
                break;
            case nameof(ViewModel.SelectedTab):
                SyncTabs();
                Reader.ChangeView(null, 0, null, true);
                break;
            case nameof(ViewModel.ShowsEditor):
                PlacePlayer();
                break;
            case nameof(ViewModel.ShowsCandidate):
                SyncTabs();
                break;
            case nameof(ViewModel.IsEditing) when ViewModel.IsEditing:
                DispatcherQueue.TryEnqueue(() => (ViewModel.IsEditingTranscript ? TranscriptEditor : (Control)SummaryEditor).Focus(FocusState.Programmatic));
                break;
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string id && id == App.Meetings.ActiveMeetingId)
        {
            DispatcherQueue.TryEnqueue(() => Frame.Navigate(typeof(MeetingRecordingPage)));
            return;
        }
        _meetingId = e.Parameter as string ?? "";
        ViewModel.Load(_meetingId);
        ShowPeople(ViewModel.Participants);
        RenderVideo();
        SyncTabs();
        UpdateStatusSeverity();
        if (ChatTarget is { } target && target.Citation.MeetingId == ViewModel.MeetingId) ShowCitedPassage(target);
        else ChatTarget = null;
    }

    /// <summary>The passage a chat answer cited, set just before navigating here. The shell clears it when another
    /// page opens.</summary>
    public static MeetingChatDocumentTarget? ChatTarget { get; set; }

    private void AskInChat_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.HasMeeting) (App.Window as MainWindow)?.ShellPage?.OpenChat(ViewModel.MeetingId);
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        base.OnNavigatingFrom(e);
        if (_leaveWithoutSaving || ViewModel.SavePendingEdits()) return;
        e.Cancel = true;
        _leaveWithoutSaving = true;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) ViewModel.SavePendingEdits();
    }

    private void OnWindowClosed(object sender, WindowEventArgs args) => ViewModel.SavePendingEdits();

    /// <summary>
    /// macOS "Referenced passage": the excerpt at the top of the meeting, on the tab it came from. A
    /// transcript or summary line is also scrolled to and outlined. When the text has changed since the
    /// answer, the original excerpt stays and says so.
    /// </summary>
    private void ShowCitedPassage(MeetingChatDocumentTarget target)
    {
        var citation = target.Citation;
        BackLabel.Text = "Back to Chat";
        AutomationProperties.SetName(BackButton, "Back to chat");
        CitedPassageTitle.Text = "Referenced passage · " + citation.Kind.Label();
        CitedPassageText.Text = citation.Excerpt;
        string[] texts = citation.Kind switch
        {
            MeetingChatSourceKind.Transcript => [ViewModel.StoredTranscript, ViewModel.Transcript],
            MeetingChatSourceKind.ManualNotes => [ViewModel.ManualNotes],
            MeetingChatSourceKind.GeneratedNotes => [ViewModel.Summary],
            _ => [ViewModel.Title]
        };
        var (text, range) = texts.Select(candidate => (Text: candidate, Range: target.Locate(candidate))).FirstOrDefault(item => item.Range is not null);
        CitedPassageChanged.Visibility = Shown(range is null);
        CitedPassage.Visibility = Visibility.Visible;

        // The tab bar reports its first tab again while it loads, so the tab is chosen after that. The
        // document also has to be laid out before it can scroll.
        void Show(object sender, RoutedEventArgs e)
        {
            Loaded -= Show;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                ViewModel.SelectedTab = citation.Kind switch
                {
                    MeetingChatSourceKind.Transcript => MeetingDetailTab.Transcript,
                    MeetingChatSourceKind.ManualNotes => MeetingDetailTab.UserNotes,
                    _ => MeetingDetailTab.Summary
                };
                UpdateLayout();
                if (range is null) return;
                if (target.ShowsTranscript && MeetingChatDocumentTarget.TranscriptMessageIndex(text, range) is { } message) SavedTranscript.Reveal(message);
                else if (citation.Kind == MeetingChatSourceKind.GeneratedNotes) SummaryView.Reveal(MeetingNotesBlocks.LineOf(text, range.Location));
            });
        }
        Loaded += Show;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        // A cited meeting returns to the conversation it came from.
        if (ChatTarget is { } target && App.MeetingChat is { } chat && chat.Sessions.Any(item => item.Id == target.SessionId))
        {
            chat.SelectChat(target.SessionId);
            (App.Window as MainWindow)?.ShellPage?.OpenChat();
        }
        else if (Frame.CanGoBack) Frame.GoBack();
    }

    private void OnRecordingStarted(object? sender, EventArgs e) => Frame.Navigate(typeof(MeetingRecordingPage));

    private void OpenMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string { Length: > 0 } id }) Frame.Navigate(typeof(MeetingDetailPage), id);
    }

    private void OnLibraryChanged(object? sender, EventArgs e) =>
        (App.Window as MainWindow)?.ShellPage?.RefreshMeetingFolders();

    private void OnMeetingRemoved(object? sender, EventArgs e) =>
        BackButton.Focus(FocusState.Programmatic);

    private void OnRenderingFrame(object? sender, object e) => ViewModel.RefreshPlaybackPosition();

    private void Waveform_Seeked(object? sender, double fraction) =>
        ViewModel.SeekTo(fraction * ViewModel.PlaybackDurationSeconds);

    private void Edit_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.ToggleEditingCommand.Execute(null);
    }

    private void Save_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.SavePendingEdits();
    }

    private void TitleEditor_GotFocus(object sender, RoutedEventArgs e) => TitleText.Visibility = Visibility.Collapsed;

    private void TitleEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        TitleText.Visibility = Visibility.Visible;
        ViewModel.CommitTitle();
    }

    private void TitleEditor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (global::Windows.System.VirtualKey.Enter or global::Windows.System.VirtualKey.Escape)) return;
        e.Handled = true;
        DetailTabBar.Focus(FocusState.Programmatic);
    }

    private void DetailTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is { } item)
            ViewModel.SelectedTab = item == SummaryTabItem ? MeetingDetailTab.Summary
                : item == UserNotesTabItem ? MeetingDetailTab.UserNotes : MeetingDetailTab.Transcript;
    }

    private void CandidateBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is { } item && ViewModel.HasCandidate) ViewModel.ShowsCandidate = item == NewTranscriptItem;
    }

    private void SyncTabs()
    {
        var tab = ViewModel.SelectedTab switch
        {
            MeetingDetailTab.Summary => SummaryTabItem,
            MeetingDetailTab.UserNotes => UserNotesTabItem,
            _ => TranscriptTabItem
        };
        if (DetailTabBar.SelectedItem != tab) DetailTabBar.SelectedItem = tab;
        var transcript = ViewModel.ShowsCandidate ? NewTranscriptItem : CurrentTranscriptItem;
        if (CandidateBar.SelectedItem != transcript) CandidateBar.SelectedItem = transcript;
    }

    private void UpdateStatusSeverity() =>
        StatusBar.Severity = ViewModel.IsStatusError ? InfoBarSeverity.Error
            : ViewModel.IsStatusWarning ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;

    private void ApplyLayout(double width)
    {
        if (width <= 0) return;
        Stack(TitleRow, HeaderActions, width < StackedActionsWidth, StackedActionsSpacing);
        Stack(ContextStrip, TabWell, width < StackedTabsWidth, StackedTabsSpacing);
        FolderName.MaxWidth = PeopleLabel.MaxWidth = width < WidePillsWidth ? NarrowPillNameWidth : WidePillNameWidth;
    }

    private static void Stack(Grid row, FrameworkElement trailing, bool stacked, double spacing)
    {
        Grid.SetRow(trailing, stacked ? 1 : 0);
        Grid.SetColumn(trailing, stacked ? 0 : 1);
        row.RowSpacing = stacked ? spacing : 0;
    }

    private void PlacePlayer()
    {
        if (ActualHeight <= 0) return;
        var slot = ActualHeight < ShortPageHeight && !ViewModel.ShowsEditor ? DocumentPlayerSlot : HeaderPlayerSlot;
        if (AudioHost.Parent != slot)
        {
            ((Grid)AudioHost.Parent).Children.Remove(AudioHost);
            slot.Children.Add(AudioHost);
            AudioHost.Margin = slot == HeaderPlayerSlot ? default : new Thickness(0, 0, 0, DocumentPlayerSpacing);
        }
        HeaderPlayerSlot.Visibility = Shown(slot == HeaderPlayerSlot && AudioHost.Visibility == Visibility.Visible);
    }

    private void Folder_Click(object sender, RoutedEventArgs e) =>
        MeetingFolderMenu.Show(FolderButton, ViewModel.FolderId, false, ViewModel.MoveToFolder, ViewModel.CreateFolderAndMove);

    private void MoreActionsMenu_Opening(object? sender, object e) => FillTemplates(TemplateMenu.Items);

    private void InvitationTemplateMenu_Opening(object? sender, object e)
    {
        if (sender is MenuFlyout menu) FillTemplates(menu.Items);
    }

    private void FillTemplates(IList<MenuFlyoutItemBase> items) =>
        MeetingTemplateMenu.Fill(items, ViewModel.BuiltInTemplates.Concat(ViewModel.CustomTemplates), ViewModel.SelectedTemplate,
            ViewModel.CanGenerateSummary, ViewModel.ChooseTemplate, Frame);

    private async void Transcript_RenameRequested(object? sender, SpeakerRenameRequest request)
    {
        if (await ViewModel.DescribeSpeakerAsync(request.SourceSpeaker) is not { } rename || !request.Anchor.IsLoaded) return;
        var panel = new SpeakerRenamePanel(rename);
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        panel.Cancelled += (_, _) => flyout.Hide();
        panel.Reverted += (_, _) => { if (ViewModel.RevertSpeaker(request.SourceSpeaker)) flyout.Hide(); };
        panel.Applied += (_, choice) =>
        {
            if (!ViewModel.RenameSpeaker(request.SourceSpeaker, choice.Name)) return;
            flyout.Hide();
            if (choice.AddToPeople)
                UpdatePeople(() => MeetingParticipants.Add(App.Library.Profile.RootDirectory, _meetingId, choice.Name, choice.Email));
        };
        flyout.ShowAt(request.Anchor);
    }

    /// <summary>macOS MeetingParticipantsView label, count, and popover list.</summary>
    private void ShowPeople(IReadOnlyList<MeetingParticipant> people)
    {
        var description = people.Count == 1 ? "1 person" : $"{people.Count} people";
        PeopleLabel.Text = people.Count == 0 ? "Add people" : people[0].DisplayName;
        PeopleMore.Text = $"+{people.Count - 1}";
        PeopleMore.Visibility = Shown(people.Count > 1);
        var help = people.Count == 0 ? "Add people to this meeting" : $"Show {description}";
        ToolTipService.SetToolTip(PeopleButton, help);
        AutomationProperties.SetName(PeopleButton, people.Count == 0 ? help : $"{description} in this meeting");
        AddPeopleIcon.Visibility = Shown(people.Count == 0);
        PeopleIcon.Visibility = Shown(people.Count > 0);
        PeopleCount.Text = people.Count == 0 ? "" : description;
        PeopleEmpty.Visibility = Shown(people.Count == 0);
        PeopleList.ItemsSource = people;
        _ = ViewModel.LoadSharedMeetingsAsync();
    }

    private void AddPerson_Click(object sender, RoutedEventArgs e)
    {
        AddPersonForm.Visibility = Visibility.Visible;
        PersonNameBox.Focus(FocusState.Programmatic);
    }

    private void CancelPerson_Click(object sender, RoutedEventArgs e) => ClosePersonForm();

    private void PeopleFlyout_Closed(object? sender, object e) => ClosePersonForm();

    private void ClosePersonForm()
    {
        AddPersonForm.Visibility = Visibility.Collapsed;
        PersonNameBox.Text = PersonEmailBox.Text = "";
    }

    private void PersonBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != global::Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        SavePerson_Click(sender, e);
    }

    private void SavePerson_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(PersonNameBox.Text) && string.IsNullOrWhiteSpace(PersonEmailBox.Text))
        {
            PersonNameBox.Focus(FocusState.Programmatic);
            return;
        }
        UpdatePeople(() => MeetingParticipants.Add(App.Library.Profile.RootDirectory, _meetingId, PersonNameBox.Text, PersonEmailBox.Text));
        ClosePersonForm();
    }

    private void RemovePerson_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            UpdatePeople(() => MeetingParticipants.Remove(App.Library.Profile.RootDirectory, _meetingId, id));
    }

    private async void UpdatePeople(Func<IReadOnlyList<MeetingParticipant>> change)
    {
        try { ShowPeople(change()); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            PeopleFlyout.Hide();
            await App.Dialogs.ShowWarningAsync(exception.Message, "Couldn't Update People");
        }
    }

    private void OnScreenRecordingChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RenderVideo);

    private string _videoMode = "Video";
    private string? _selectedClipId;
    private string _renderedVideo = "";
    private MediaPlayerElement? _videoPlayer;

    /// <summary>Port of macOS MeetingMediaView: a clip picker ("Part n · time"), one player, and a
    /// Video/Audio switch when the meeting also kept a separate audio recording.</summary>
    private void RenderVideo()
    {
        var clips = _meetingId.Length > 0 ? App.ScreenRecording.Clips(_meetingId) : [];
        var hasAudio = ViewModel.HasRecording;
        var selected = clips.FirstOrDefault(clip => clip.Id == _selectedClipId) ?? clips.FirstOrDefault();
        var showVideo = selected is not null && (_videoMode == "Video" || !hasAudio);
        var key = $"{string.Join(',', clips.Select(clip => clip.Id))}|{hasAudio}|{_videoMode}|{selected?.Id}";
        AudioHost.Visibility = Shown(hasAudio && !showVideo);
        PlacePlayer();
        if (showVideo && ViewModel.IsPlaying) ViewModel.PauseCommand.Execute(null);
        if (key == _renderedVideo) return;
        _renderedVideo = key;
        StopVideo();
        VideoPanel.Children.Clear();
        VideoPanel.Visibility = clips.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (clips.Count == 0) return;
        if (hasAudio)
        {
            var media = new SelectorBar();
            foreach (var mode in new[] { "Video", "Audio" })
                media.Items.Add(new SelectorBarItem { Text = mode, IsSelected = mode == _videoMode });
            media.SelectionChanged += (bar, _) => { _videoMode = bar.SelectedItem?.Text ?? "Video"; RenderVideo(); };
            AutomationProperties.SetName(media, "Media");
            VideoPanel.Children.Add(media);
        }
        if (!showVideo || selected is null) return;
        if (clips.Count > 1)
        {
            var parts = new ComboBox { MinWidth = 200 };
            for (var index = 0; index < clips.Count; index++)
                parts.Items.Add(new ComboBoxItem { Content = $"Part {index + 1} · {clips[index].CapturedAt.ToLocalTime():t}", Tag = clips[index].Id });
            parts.SelectedIndex = clips.ToList().FindIndex(clip => clip.Id == selected.Id);
            parts.SelectionChanged += (_, _) => { _selectedClipId = (parts.SelectedItem as ComboBoxItem)?.Tag as string; RenderVideo(); };
            AutomationProperties.SetName(parts, "Recording");
            VideoPanel.Children.Add(parts);
        }
        if (App.ScreenRecording.MediaPath(selected) is not { } path)
        {
            VideoPanel.Children.Add(new TextBlock { Text = "Screen recording unavailable", Foreground = Themes.ThemeBrushes.Get("MuesliTextSecondaryBrush") });
            return;
        }
        _videoPlayer = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, MinHeight = 220, MaxHeight = 400,
            Source = global::Windows.Media.Core.MediaSource.CreateFromUri(new Uri(path))
        };
        AutomationProperties.SetAutomationId(_videoPlayer, "MeetingVideoPlayer");
        VideoPanel.Children.Add(_videoPlayer);
    }

    private void StopVideo()
    {
        if (_videoPlayer is null) return;
        _videoPlayer.MediaPlayer?.Pause();
        _videoPlayer.Source = null;
        _videoPlayer = null;
    }
}
