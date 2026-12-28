using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingDetailPage : Page
{
    public MeetingDetailViewModel ViewModel { get; } = new(
        App.Library,
        App.Settings,
        App.Meetings,
        App.Clipboard,
        App.FilePickers,
        App.Dialogs,
        App.UiDispatcher);

    private void VoiceCalendarOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            e.AcceptedOperation = global::Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
    }

    private async void VoiceCalendarDrop(object sender, DragEventArgs e)
    {
        var id = ViewModel.MeetingId;
        var content = "";
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.Count == 1 && items[0] is global::Windows.Storage.StorageFile file &&
                file.FileType.Equals(".ics", StringComparison.OrdinalIgnoreCase) &&
                (await file.GetBasicPropertiesAsync()).Size <= 1048576)
                content = await global::Windows.Storage.FileIO.ReadTextAsync(file);
        }
        catch (Exception) { /* Invalid or unreadable invitations leave no attendee hints. */ }
        if (ViewModel.MeetingId == id && ViewModel.VoiceEnabled) ViewModel.ApplyInvitation(content);
    }

    private void ReviewVoice(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: SpeakerAliasItem pair } || !ViewModel.VoiceSuggestions.Contains(pair)) return;
        ViewModel.RememberVoice = false;
        ViewModel.AliasSource = pair.Source;
        ViewModel.AliasReplacement = pair.Replacement;
    }

    public MeetingDetailPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ViewModel.IsStatusError)
                or nameof(ViewModel.IsStatusWarning)
                or nameof(ViewModel.IsWorking)
                or nameof(ViewModel.IsStatusOpen)
                or null
                or "")
            {
                UpdateStatusSeverity();
            }

            if (args.PropertyName == nameof(ViewModel.Transcript)) SavedTranscriptFeed.Update(null, ViewModel.Transcript);

            if (args.PropertyName == nameof(ViewModel.IsPlaying))
            {
                // Drive the playhead once per rendered frame, only while audio plays.
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRenderingFrame;
                if (ViewModel.IsPlaying) Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += OnRenderingFrame;
            }

            if (args.PropertyName is nameof(ViewModel.ShowNotesTab) or null or "")
            {
                SyncTabBar();
            }
        };
        // A folder move or a delete changes what the shell rail's folder rows count. The rail
        // recomputes through the shared builder; this page never counts anything itself.
        ViewModel.LibraryChanged += OnLibraryChanged;
        // Deleting removes the whole page chrome, and with it the control that had focus, so
        // WinUI fell back to the first focusable element in the window — the sidebar's collapse
        // toggle. Put focus on the one action the page still offers instead.
        ViewModel.MeetingRemoved += OnMeetingRemoved;
        ViewModel.RecordingStarted += OnRecordingStarted;
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            SyncTabBar();
            UpdateStatusSeverity();
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
        Unloaded += (_, _) =>
        {
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= OnRenderingFrame;
            ViewModel.LibraryChanged -= OnLibraryChanged;
            ViewModel.MeetingRemoved -= OnMeetingRemoved;
            ViewModel.RecordingStarted -= OnRecordingStarted;
            ViewModel.Dispose();
        };
    }

    public Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The same rule, reachable from a DataTemplate where <c>ViewModel</c> is not in scope.</summary>
    public static Visibility StaticBoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string id && id == App.Meetings.ActiveMeetingId)
        {
            DispatcherQueue.TryEnqueue(() => Frame.Navigate(typeof(MeetingRecordingPage)));
            return;
        }
        ViewModel.Load(e.Parameter as string ?? "");
        SyncTabBar();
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

    /// <summary>
    /// macOS "Referenced passage": the excerpt at the top of the meeting, on the tab it came from. A
    /// transcript line is also scrolled to and outlined. When the text has changed since the answer, the
    /// original excerpt stays and says so.
    /// </summary>
    private void ShowCitedPassage(MeetingChatDocumentTarget target)
    {
        var citation = target.Citation;
        BackLabel.Text = "Back to Chat";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackButton, "Back to chat");
        CitedPassageTitle.Text = "Referenced passage · " + citation.Kind.Label();
        CitedPassageText.Text = citation.Excerpt;
        var text = citation.Kind switch
        {
            MeetingChatSourceKind.Transcript => ViewModel.Transcript,
            MeetingChatSourceKind.ManualNotes => ViewModel.ManualNotes,
            MeetingChatSourceKind.GeneratedNotes => ViewModel.Summary,
            _ => ViewModel.Title
        };
        var range = target.Locate(text);
        CitedPassageChanged.Visibility = BoolToVisibility(range is null);
        CitedPassage.Visibility = Visibility.Visible;
        int? index = target.ShowsTranscript && range is not null ? MeetingChatDocumentTarget.TranscriptMessageIndex(text, range) : null;

        // The tab bar reports its first tab again while it loads, so the tab is chosen after that. The
        // transcript also has to be laid out before it can scroll.
        void Show(object sender, RoutedEventArgs e)
        {
            Loaded -= Show;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                ViewModel.ShowNotesTab = !target.ShowsTranscript;
                SyncTabBar();
                UpdateLayout();
                if (index is { } message) SavedTranscriptFeed.Reveal(message);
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
    private void RelatedMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) Frame.Navigate(typeof(MeetingDetailPage), id);
    }

    private void OnLibraryChanged(object? sender, EventArgs e) =>
        (App.Window as MainWindow)?.ShellPage?.RefreshMeetingFolders();

    private void OnMeetingRemoved(object? sender, EventArgs e) =>
        BackButton.Focus(FocusState.Programmatic);

    private void OnRenderingFrame(object? sender, object e) => ViewModel.RefreshPlaybackPosition();

    private void Waveform_Seeked(object? sender, double fraction) =>
        ViewModel.SeekTo(fraction * ViewModel.PlaybackDurationSeconds);

    private void DetailTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        ViewModel.ShowNotesTab = sender.SelectedItem == NotesTabItem;
    }

    private void SyncTabBar()
    {
        var desired = ViewModel.ShowNotesTab ? NotesTabItem : TranscriptTabItem;
        if (DetailTabBar.SelectedItem != desired)
        {
            DetailTabBar.SelectedItem = desired;
        }
    }

    private void UpdateStatusSeverity()
    {
        StatusBar.Severity = ViewModel.IsWorking
            ? InfoBarSeverity.Informational
            : ViewModel.IsStatusError
                ? InfoBarSeverity.Error
                : ViewModel.IsStatusWarning
                    ? InfoBarSeverity.Warning
                    : InfoBarSeverity.Success;
    }

    /// <summary>
    /// Compact is the 720-wide window with the icon rail (~648 DIP of page). Action rows stack
    /// instead of clipping. Medium follows the 1008 window; large is 1280 with the expanded rail.
    /// The tier comes from <see cref="MuesliPageMetrics"/> rather than a private 760 threshold,
    /// and the reading cap is the shared <c>MuesliPageContentMaxWidth</c> rather than a local 980
    /// — the two things P1-04 froze.
    /// </summary>
    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;

        var compact = MuesliPageMetrics.IsCompact(width);
        ContentStack.Padding = MuesliPageMetrics.ContentPadding(width);
        ContentStack.MaxWidth = compact ? double.PositiveInfinity : ContentMaxWidth;
        ContentStack.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;

        HeaderCommands.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        HeaderCommands.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        ChromeActions.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        DetailTabWell.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        MoreActionsLabel.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        if (compact)
        {
            Grid.SetRow(ChromeActions, 1);
            Grid.SetColumn(ChromeActions, 0);
            Grid.SetColumnSpan(ChromeActions, 2);
            foreach (var button in new[] { SaveButton, CopyButton, ExportButton, MoreActionsButton })
            {
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
            }

            Grid.SetRow(SummaryTemplatePicker, 1);
            Grid.SetColumn(SummaryTemplatePicker, 0);
            Grid.SetColumnSpan(SummaryTemplatePicker, 2);
            SummaryTemplatePicker.HorizontalAlignment = HorizontalAlignment.Stretch;
            SummaryTemplatePicker.MaxWidth = double.PositiveInfinity;
            Grid.SetRow(GenerateNotesButton, 1);
            Grid.SetColumn(GenerateNotesButton, 2);
            Grid.SetColumnSpan(GenerateNotesButton, 1);
            GenerateNotesButton.HorizontalAlignment = HorizontalAlignment.Stretch;

            Grid.SetRow(SaveTranscriptButton, 1);
            Grid.SetColumn(SaveTranscriptButton, 0);
            Grid.SetColumnSpan(SaveTranscriptButton, 1);
            SaveTranscriptButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetRow(RetranscribeButton, 1);
            Grid.SetColumn(RetranscribeButton, 1);
            Grid.SetColumnSpan(RetranscribeButton, 2);
            RetranscribeButton.HorizontalAlignment = HorizontalAlignment.Stretch;

            Grid.SetRow(AliasSourceBox, 0);
            Grid.SetColumn(AliasSourceBox, 0);
            Grid.SetColumnSpan(AliasSourceBox, 3);
            Grid.SetRow(AliasReplacementBox, 1);
            Grid.SetColumn(AliasReplacementBox, 0);
            Grid.SetColumnSpan(AliasReplacementBox, 2);
            Grid.SetRow(AddAliasButton, 1);
            Grid.SetColumn(AddAliasButton, 2);
            Grid.SetColumnSpan(AddAliasButton, 1);

            FolderPicker.HorizontalAlignment = HorizontalAlignment.Stretch;
            FolderPicker.MaxWidth = double.PositiveInfinity;
            CandidateActions.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            Grid.SetRow(ChromeActions, 0);
            Grid.SetColumn(ChromeActions, 1);
            Grid.SetColumnSpan(ChromeActions, 1);
            foreach (var button in new[] { SaveButton, CopyButton, ExportButton, MoreActionsButton })
            {
                button.HorizontalAlignment = HorizontalAlignment.Left;
            }

            Grid.SetRow(SummaryTemplatePicker, 0);
            Grid.SetColumn(SummaryTemplatePicker, 1);
            Grid.SetColumnSpan(SummaryTemplatePicker, 1);
            SummaryTemplatePicker.HorizontalAlignment = HorizontalAlignment.Left;
            SummaryTemplatePicker.MaxWidth = 260;
            Grid.SetRow(GenerateNotesButton, 0);
            Grid.SetColumn(GenerateNotesButton, 2);
            Grid.SetColumnSpan(GenerateNotesButton, 1);
            GenerateNotesButton.HorizontalAlignment = HorizontalAlignment.Left;

            Grid.SetRow(SaveTranscriptButton, 0);
            Grid.SetColumn(SaveTranscriptButton, 1);
            Grid.SetColumnSpan(SaveTranscriptButton, 1);
            SaveTranscriptButton.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(RetranscribeButton, 0);
            Grid.SetColumn(RetranscribeButton, 2);
            Grid.SetColumnSpan(RetranscribeButton, 1);
            RetranscribeButton.HorizontalAlignment = HorizontalAlignment.Left;

            Grid.SetRow(AliasSourceBox, 0);
            Grid.SetColumn(AliasSourceBox, 0);
            Grid.SetColumnSpan(AliasSourceBox, 1);
            Grid.SetRow(AliasReplacementBox, 0);
            Grid.SetColumn(AliasReplacementBox, 1);
            Grid.SetColumnSpan(AliasReplacementBox, 1);
            Grid.SetRow(AddAliasButton, 0);
            Grid.SetColumn(AddAliasButton, 2);
            Grid.SetColumnSpan(AddAliasButton, 1);

            FolderPicker.HorizontalAlignment = HorizontalAlignment.Left;
            FolderPicker.MaxWidth = 280;
            CandidateActions.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    /// <summary>The shared reading-width cap; the literal is only the fallback if the key is gone.</summary>
    private static double ContentMaxWidth =>
        Application.Current.Resources["MuesliPageContentMaxWidth"] is double value ? value : 1040;
}
