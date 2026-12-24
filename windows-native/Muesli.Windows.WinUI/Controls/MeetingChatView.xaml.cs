using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;
using Windows.System;
using Windows.UI.Core;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatView : UserControl
{
    private const double ColumnWidth = 752;
    private const double ColumnInset = 24;
    private const double RowInset = 8;
    private const double IndexTopInset = 40;
    private const double EmbeddedConversationHeight = 260;
    private const string SavedQuestion = " Your question is saved here.";

    private readonly ObservableCollection<MeetingChatRow> _rows = [];
    private readonly MeetingChatListSelection _selection = new();
    private MeetingChatCoordinator? _chat;
    private MeetingChatProviderStatus _provider = MeetingChatProviderStatus.Ready;
    private MeetingChatMentionQuery? _dismissedMention;
    private MeetingChatMentionQuery? _shownMention;
    private Guid _undoIdentity;
    private string _attachmentSignature = "";
    private bool _isSyncingComposer;
    private bool _isPreparedDraft;
    private bool _isComposing;
    private bool _isConversationOpen;
    private bool _wasLocked;

    public MeetingChatView()
    {
        InitializeComponent();
        _waitingTimer.Tick += (_, _) => UpdateWaitingLabels();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IndexView.ItemsSource = HistoryList.ItemsSource = _rows;
        IndexView.SizeChanged += (_, args) => CenterIndex(args.NewSize.Width);
        ConversationView.ViewChanged += (_, _) => RememberScroll();
        TurnsHost.SizeChanged += (_, _) => FollowAnswer();
        foreach (var action in MeetingChatQuickActions.All)
        {
            SuggestionsMenu.Items.Add(PromptItem(action));
            PromptsSubmenu.Items.Add(PromptItem(action));
        }
    }

    public string? EmbeddedMeetingId { get; set; }

    private bool IsEmbedded => EmbeddedMeetingId is not null;

    private bool Locked => _chat is null || _chat.IsBusy || _chat.IsUpdatingChat;

    private Style Named(string key) => (Style)Resources[key];

    private static MainPage? Shell => (App.Window as MainWindow)?.ShellPage;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _chat = App.MeetingChat;
        if (_chat is not { } chat) { ShowUnavailable(); return; }
        chat.Changed += OnChatChanged;
        App.Settings.Changed += OnSettingsChanged;
        _wasLocked = Locked;
        if (EmbeddedMeetingId is { } id) chat.PrepareMeetingDraft(id);
        else chat.RefreshForSourceChanges();
        CheckProvider();
        Render();
        await chat.RefreshChoicesAsync();
        if (!IsEmbedded) ComposerBox.Focus(FocusState.Programmatic);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _waitingTimer.Stop();
        _selection.End();
        App.Settings.Changed -= OnSettingsChanged;
        if (_chat is not null) _chat.Changed -= OnChatChanged;
    }

    private void ShowUnavailable()
    {
        Header.Visibility = IndexView.Visibility = Composer.Visibility = Visibility.Collapsed;
        if (IsEmbedded) { Visibility = Visibility.Collapsed; return; }
        UnavailableView.Visibility = Visibility.Visible;
    }

    private void OnChatChanged()
    {
        if (DispatcherQueue.HasThreadAccess) ChatChanged();
        else DispatcherQueue.TryEnqueue(ChatChanged);
    }

    private void ChatChanged()
    {
        var locked = Locked;
        if (_wasLocked && !locked && EmbeddedMeetingId is { } id) _chat?.PrepareMeetingDraft(id);
        _wasLocked = locked;
        Render();
    }

    private void OnSettingsChanged(object? sender, MuesliSettings settings) => DispatcherQueue.TryEnqueue(() =>
    {
        CheckProvider();
        if (_chat is { } chat) RenderComposer(chat);
    });

    private void CheckProvider() => _provider = ProviderStatus(App.Settings.Load());

    private static MeetingChatProviderStatus ProviderStatus(MuesliSettings settings) =>
        MeetingChatProviderStatus.For(settings, MeetingSummaryService.IsChatGptSignedIn(App.ComputerUse.ChatGpt.IsSignedIn));

    private static Visibility Shown(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Render()
    {
        if (_chat is not { } chat) return;
        var hasSession = chat.SelectedSessionId is not null;
        var isResting = IsEmbedded && !_isComposing && !_isConversationOpen && !chat.IsBusy && chat.ErrorMessage is null;
        var showsConversation = IsEmbedded ? _isConversationOpen && chat.Turns.Count > 0 : hasSession;
        var isFramed = IsEmbedded && _isConversationOpen;

        Header.Visibility = Shown(!IsEmbedded || _isConversationOpen || (hasSession && !isResting));
        HeaderDivider.Visibility = Shown(isFramed);
        BackGroup.Visibility = Shown(!IsEmbedded && hasSession);
        TitleText.Text = chat.SelectedSession?.Title ?? "Chat";
        TitleText.Visibility = Shown(!IsEmbedded);
        EmbeddedTitle.Visibility = OpenFullButton.Visibility = Shown(IsEmbedded);
        EmbeddedSubtitle.Text = chat.SelectedSession?.Title ?? "";
        EmbeddedSubtitle.Visibility = Shown(hasSession);
        RenderConversationButton(IsEmbedded && (hasSession || _isConversationOpen));
        NewChatButton.IsEnabled = !Locked;

        IndexView.Visibility = Shown(!IsEmbedded && !hasSession);
        ConversationView.Visibility = Shown(showsConversation);
        ConversationView.Height = IsEmbedded ? EmbeddedConversationHeight : double.NaN;
        ConversationRow.Height = IsEmbedded ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Composer.Visibility = Shown(!isResting);
        RestingComposer.Visibility = Shown(isResting);
        Surface.Style = Named(isFramed ? "ChatFramedSurfaceStyle" : "ChatPageSurfaceStyle");

        if (isResting) RenderResting(chat);
        RenderRows(chat);
        RenderComposer(chat);
        RenderTurns(chat);
    }

    private void RenderConversationButton(bool isAvailable)
    {
        ConversationButton.Visibility = Shown(isAvailable);
        var label = _isConversationOpen ? "Hide conversation" : "Show conversation";
        ConversationIcon.Glyph = _isConversationOpen ? "\uE70D" : "\uE70E";
        ToolTipService.SetToolTip(ConversationButton, label);
        AutomationProperties.SetName(ConversationButton, label);
    }

    private void RenderResting(MeetingChatCoordinator chat)
    {
        var isAboutThisMeeting = AttachedIds(chat) is [var only] && only == EmbeddedMeetingId;
        RestingText.Text = chat.ComposerDraft.Length > 0 ? chat.ComposerDraft
            : chat.Turns.Count > 0 ? "Continue conversation\u2026"
            : isAboutThisMeeting ? "Ask about this meeting\u2026" : "What\u2019s on your mind?";
        AutomationProperties.SetName(RestingComposer, "Chat. " + RestingText.Text);
        ToolTipService.SetToolTip(RestingComposer, "Searching: " + ScopeLabel(chat));
    }

    private void CenterIndex(double width)
    {
        var side = Math.Max(0, (width - ColumnWidth) / 2) + ColumnInset - RowInset;
        IndexView.Padding = new Thickness(side, IndexTopInset, side, ColumnInset);
    }

    private void RenderRows(MeetingChatCoordinator chat)
    {
        _selection.Keep(chat.Sessions.Select(session => session.Id).ToHashSet());
        for (var index = 0; index < chat.Sessions.Count; index++)
        {
            var session = chat.Sessions[index];
            var known = -1;
            for (var candidate = index; candidate < _rows.Count && known < 0; candidate++)
                if (_rows[candidate].Id == session.Id) known = candidate;
            if (known < 0) _rows.Insert(index, new MeetingChatRow(session.Id));
            else if (known != index) _rows.Move(known, index);
            _rows[index].Update(session, chat.Mutations.TryGetValue(session.Id, out var mutation) ? mutation : null,
                _selection.Contains(session.Id), chat.SelectedSessionId == session.Id);
        }
        while (_rows.Count > chat.Sessions.Count) _rows.RemoveAt(_rows.Count - 1);

        var selected = _selection.Selected.Count;
        RecentHeader.Visibility = Shown(_rows.Count > 0);
        HistoryEmpty.Visibility = Shown(_rows.Count == 0);
        IndexEmpty.Visibility = Shown(_rows.Count == 0 || chat.HasNothingSaved);
        IndexEmpty.Text = chat.HasNothingSaved
            ? "Nothing is saved yet. Record or import a meeting, or dictate something, and you can ask about it here."
            : "Your conversations will appear here.";
        SelectButton.Content = _selection.IsSelecting ? "Done" : "Select";
        SelectedCount.Text = $"{selected} selected";
        SelectedCount.Visibility = DeleteSelectedButton.Visibility = Shown(selected > 0);
        DeleteSelectedButton.IsEnabled = !_selection.Selected.Any(chat.Mutations.ContainsKey);
        SuggestionsButton.IsEnabled = !Locked;
    }

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void RecentList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_chat is not { } chat || e.ClickedItem is not MeetingChatRow { IsPending: false } row) return;
        var order = _rows.Select(item => item.Id).ToList();
        if (_selection.Click(row.Id, IsDown(VirtualKey.Control), IsDown(VirtualKey.Shift), order, chat.Mutations.ContainsKey)) chat.SelectChat(row.Id);
        else RenderRows(chat);
    }

    private void HistoryList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_chat is not { } chat || e.ClickedItem is not MeetingChatRow { IsPending: false } row) return;
        HistoryFlyout.Hide();
        _isConversationOpen = true;
        chat.SelectChat(row.Id);
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        _selection.Toggle();
        if (_chat is { } chat) RenderRows(chat);
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e) => await DeleteAsync(_selection.Selected.ToList());

    private void ChatList_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (_chat is not { } chat || Ancestor<ListViewItem>(args.OriginalSource as DependencyObject) is not { Content: MeetingChatRow { IsPending: false } row } container) return;
        var isHistory = ReferenceEquals(sender, HistoryList);
        var targets = isHistory ? [row.Id] : _selection.Targets(row.Id);
        var menu = new MenuFlyout();
        if (targets.Count == 1) menu.Items.Add(MenuItem("Rename", "\uE8AC", () => RenameAsync(row.Id, row.Title)));
        var delete = MenuItem(targets.Count == 1 ? "Delete" : $"Delete {targets.Count} chats", "\uE74D", () => DeleteAsync(targets));
        delete.IsEnabled = !targets.Any(chat.Mutations.ContainsKey);
        menu.Items.Add(delete);
        if (args.TryGetPosition(container, out var point)) menu.ShowAt(container, point);
        else menu.ShowAt(container);
        args.Handled = true;

        MenuFlyoutItem MenuItem(string text, string glyph, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) =>
            {
                HistoryFlyout.Hide();
                await run();
            };
            return item;
        }
    }

    private static T? Ancestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T) element = VisualTreeHelper.GetParent(element);
        return element as T;
    }

    private ContentDialog Dialog(string title, object? content, string primary, ContentDialogButton defaultButton = ContentDialogButton.Primary) => new()
    {
        XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = content,
        PrimaryButtonText = primary, CloseButtonText = "Cancel", DefaultButton = defaultButton
    };

    private async Task<string?> AskForTextAsync(string title, string value, string placeholder, string primary)
    {
        var box = new TextBox { Text = value, PlaceholderText = placeholder };
        AutomationProperties.SetName(box, placeholder);
        var dialog = Dialog(title, box, primary);
        dialog.IsPrimaryButtonEnabled = value.Trim().Length > 0;
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Text.Trim().Length > 0;
        dialog.Opened += (_, _) => box.SelectAll();
        return await dialog.ShowAsync() == ContentDialogResult.Primary && box.Text.Trim() is { Length: > 0 } text ? text : null;
    }

    private async Task RenameAsync(Guid id, string title)
    {
        if (await AskForTextAsync("Rename chat", title, "Chat title", "Save") is { } name && _chat is { } chat) await chat.RenameChatAsync(id, name);
    }

    private async Task DeleteAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        var dialog = Dialog(ids.Count == 1 ? "Delete this chat?" : $"Delete {ids.Count} chats?",
            new TextBlock { Text = "Your meetings and dictations are not deleted.", TextWrapping = TextWrapping.Wrap }, "Delete", ContentDialogButton.Close);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && _chat is { } chat) await chat.DeleteChatsAsync(ids);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _chat?.ShowIndex();

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        _chat?.StartDraft(EmbeddedMeetingId is { } id ? new MeetingChatScope(MeetingChatSelection.Meetings([id])) : null);
        _isConversationOpen = false;
        _isComposing = true;
        Render();
        ComposerBox.Focus(FocusState.Programmatic);
    }

    private void Expand_Click(object sender, RoutedEventArgs e)
    {
        _isComposing = true;
        Render();
        ComposerBox.Focus(FocusState.Programmatic);
    }

    private void Conversation_Click(object sender, RoutedEventArgs e)
    {
        _isConversationOpen = !_isConversationOpen;
        if (!_isConversationOpen) _isComposing = false;
        Render();
    }

    private void OpenFull_Click(object sender, RoutedEventArgs e) => Shell?.NavigateTo("askmeetings");

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private static void OpenSettings() => Shell?.NavigateTo("settings");

    private void RenderComposer(MeetingChatCoordinator chat)
    {
        var needsMeeting = chat.ErrorMessage == MeetingChatCoordinator.EmptyScopeMessage && IsEmbedded;
        AskThisMeetingButton.Visibility = Shown(needsMeeting);
        AskThisMeetingButton.IsEnabled = !Locked;
        ErrorText.Text = chat.ErrorMessage ?? "";
        ErrorText.Visibility = Shown(chat.ErrorMessage is not null && !needsMeeting);
        ProviderNotice.Visibility = Shown(!_provider.IsReady);
        ProviderNoticeText.Text = _provider.Message + (chat.ComposerDraft.Trim().Length > 0 ? SavedQuestion : "");
        SavingText.Text = chat.Phase.Length == 0 ? "Saving question" : chat.Phase;
        SavingText.Visibility = Shown(chat.IsBusy && chat.ActiveTurnId is null);

        SyncComposerText(chat);
        RenderAttachments(chat);
        ContextButton.IsEnabled = ModelButton.IsEnabled = !Locked;
        StopButton.Visibility = Shown(chat.IsBusy);
        SendButton.Visibility = Shown(!chat.IsBusy);
        SendButton.IsEnabled = !Locked && chat.ComposerDraft.Trim().Length > 0;
        RenderModel();
        RenderMention(chat);
    }

    private void SyncComposerText(MeetingChatCoordinator chat)
    {
        var draft = chat.ComposerDraft.Replace("\r\n", "\r").Replace('\n', '\r');
        if (ComposerBox.Text != draft)
        {
            _isSyncingComposer = true;
            var caret = ComposerBox.SelectionStart;
            ComposerBox.Text = draft;
            ComposerBox.SelectionStart = Math.Min(caret, draft.Length);
            _isSyncingComposer = false;
        }
        if (_undoIdentity == chat.ComposerUndoIdentity) return;
        _undoIdentity = chat.ComposerUndoIdentity;
        ComposerBox.ClearUndoRedoHistory();
    }

    private void RenderAttachments(MeetingChatCoordinator chat)
    {
        var scope = ScopeLabel(chat);
        var dates = MeetingChatScopePresentation.DateLabel(chat.Scope);
        var attached = AttachedIds(chat);
        ScopeText.Text = attached is { Count: > 0 } ? dates ?? "" : string.Join(" \u00B7 ", new[] { scope, dates }.OfType<string>());
        ToolTipService.SetToolTip(ScopeText, ScopeText.Text);
        ToolTipService.SetToolTip(ContextButton, "Add context. Searching: " + scope);

        var chips = (attached ?? []).Where(id => id != EmbeddedMeetingId)
            .Select(id => (Id: id, Title: chat.SourceChoices.FirstOrDefault(item => item.Id == id)?.Title ?? "Unavailable meeting")).ToList();
        AttachmentScroll.Visibility = Shown(chips.Count > 0);
        var signature = string.Join('|', chips) + Locked;
        if (signature == _attachmentSignature) return;
        _attachmentSignature = signature;
        AttachmentList.Children.Clear();
        foreach (var (id, title) in chips)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(new FontIcon { Glyph = "\uE8A5", FontSize = 12 });
            content.Children.Add(new TextBlock { Text = title, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis });
            content.Children.Add(new FontIcon { Glyph = "\uE711", FontSize = 9 });
            var chip = new Button { Content = content, Style = Named("ChatChipStyle"), IsEnabled = !Locked };
            ToolTipService.SetToolTip(chip, $"Remove {title} from context");
            AutomationProperties.SetName(chip, $"Remove {title} from context");
            chip.Click += async (_, _) => await chat.RemoveMeetingFromScopeAsync(id);
            AttachmentList.Children.Add(chip);
        }
    }

    private static IReadOnlyList<string>? AttachedIds(MeetingChatCoordinator chat) =>
        chat.Scope.Selection.Kind == MeetingChatSelectionKind.Meetings ? chat.Scope.Selection.Ids : null;

    private static string ScopeLabel(MeetingChatCoordinator chat) => MeetingChatScopePresentation.ScopeLabel(chat.Scope,
        id => App.Library.History.LoadMeetingFolders().FirstOrDefault(item => item.Id == id)?.Name, chat.SourceChoices);

    private void ComposerBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncingComposer || _chat is null) return;
        _dismissedMention = null;
        _chat.ComposerDraft = ComposerBox.Text;
    }

    private void ComposerBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_chat is not null && !_isSyncingComposer) RenderMention(_chat);
    }

    private void ComposerBox_GotFocus(object sender, RoutedEventArgs e)
    {
        PromptBox.Style = Named("ChatFocusedPromptBoxStyle");
        _isComposing = true;
    }

    private void ComposerBox_LostFocus(object sender, RoutedEventArgs e)
    {
        PromptBox.Style = Named("ChatPromptBoxStyle");
        if (IsEmbedded) DispatcherQueue.TryEnqueue(RestWhenLeft);
    }

    private void RestWhenLeft()
    {
        if (_chat is not { } chat || XamlRoot is null || chat.ComposerDraft.Length > 0) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is not DependencyObject focused) return;
        var isInPage = false;
        for (DependencyObject? element = focused; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, this)) return;
            isInPage |= ReferenceEquals(element, XamlRoot.Content);
        }
        if (!isInPage) return;
        _isComposing = false;
        Render();
    }

    private MeetingChatMentionQuery? CurrentMention()
    {
        if (_chat is null || Locked) return null;
        var mention = MeetingChatMentionQuery.Find(ComposerBox.Text, ComposerBox.SelectionStart, ComposerBox.SelectionLength);
        return mention is null || mention == _dismissedMention ? null : mention;
    }

    private void RenderMention(MeetingChatCoordinator chat)
    {
        var mention = CurrentMention();
        MentionPanel.Visibility = Shown(mention is not null);
        if (mention is null) { _shownMention = null; return; }
        if (mention == _shownMention) return;
        _shownMention = mention;
        var attached = AttachedIds(chat);
        var matches = chat.SourceChoices
            .Where(item => mention.Query.Length == 0 || item.Title.Contains(mention.Query, StringComparison.CurrentCultureIgnoreCase))
            .Select(item => new MeetingChatMentionRow(item, attached?.Contains(item.Id) == true)).ToList();
        MentionList.ItemsSource = matches;
        MentionList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        MentionList.Visibility = Shown(matches.Count > 0);
        MentionEmpty.Visibility = Shown(matches.Count == 0);
        MentionEmpty.Text = chat.SourceChoices.Count == 0 ? "There are no saved meetings to attach yet." : $"No meetings match \u201C{mention.Query}\u201D.";
        MentionNote.Visibility = Shown(attached is null && matches.Count > 0);
    }

    private void MoveMention(int step)
    {
        if (MentionList.Items.Count == 0) return;
        MentionList.SelectedIndex = Math.Clamp(MentionList.SelectedIndex + step, 0, MentionList.Items.Count - 1);
        MentionList.ScrollIntoView(MentionList.SelectedItem);
    }

    private async void MentionList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MeetingChatMentionRow row && _shownMention is { } mention) await AttachMeetingAsync(row.Meeting, mention);
    }

    private async Task AttachMeetingAsync(MeetingChatSourceChoice meeting, MeetingChatMentionQuery mention)
    {
        if (_chat is not { } chat) return;
        var original = chat.ComposerDraft;
        if (!await chat.AddMeetingToScopeAsync(meeting.Id)) return;
        if (chat.ComposerDraft == original)
        {
            chat.ComposerDraft = mention.RemovingFrom(original);
            ComposerBox.SelectionStart = Math.Min(mention.Start, ComposerBox.Text.Length);
        }
        _dismissedMention = null;
        ComposerBox.Focus(FocusState.Programmatic);
    }

    private void Mention_Click(object sender, RoutedEventArgs e)
    {
        if (_chat is not { } chat) return;
        var text = chat.ComposerDraft;
        var caret = Math.Clamp(ComposerBox.SelectionStart, 0, text.Length);
        var trigger = caret == 0 || char.IsWhiteSpace(text[caret - 1]) ? "@" : " @";
        chat.ComposerDraft = text.Insert(caret, trigger);
        ComposerBox.SelectionStart = caret + trigger.Length;
        _dismissedMention = null;
        ComposerBox.Focus(FocusState.Programmatic);
        RenderMention(chat);
    }

    private async void ComposerBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_chat is not { } chat) return;
        var isShifted = IsDown(VirtualKey.Shift);
        if (CurrentMention() is { } mention)
        {
            switch (e.Key)
            {
                case VirtualKey.Up: e.Handled = true; MoveMention(-1); return;
                case VirtualKey.Down: e.Handled = true; MoveMention(1); return;
                case VirtualKey.Escape: e.Handled = true; _dismissedMention = mention; RenderMention(chat); return;
                case VirtualKey.Tab when !isShifted:
                case VirtualKey.Enter when !isShifted:
                    e.Handled = true;
                    if (MentionList.SelectedItem is MeetingChatMentionRow row) await AttachMeetingAsync(row.Meeting, mention);
                    return;
            }
        }
        if (e.Key != VirtualKey.Enter || isShifted) return;
        e.Handled = true;
        await SendAsync();
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendAsync();

    private void Stop_Click(object sender, RoutedEventArgs e) => _chat?.Stop();

    private async Task SendAsync()
    {
        if (_chat is not { } chat || Locked || chat.ComposerDraft.Trim().Length == 0) return;
        CheckProvider();
        if (!_provider.IsReady) { RenderComposer(chat); return; }
        var isDraft = _isPreparedDraft;
        _isPreparedDraft = false;
        _isConversationOpen = true;
        _followsAnswer = true;
        await chat.SendAsync(chat.ComposerDraft, isDraft);
        _followsAnswer = true;
        FollowAnswer();
    }

    private async void AskThisMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (_chat is not { } chat || EmbeddedMeetingId is not { } id) return;
        var draft = chat.ComposerDraft;
        if (await chat.AddMeetingToScopeAsync(id) && chat.ComposerDraft == draft) await SendAsync();
    }

    private MenuFlyoutItem PromptItem(MeetingChatQuickAction action)
    {
        var item = new MenuFlyoutItem { Text = action.Label() };
        item.Click += async (_, _) => await PrepareAsync(action, App.Settings.Load().UserName);
        return item;
    }

    private async Task PrepareAsync(MeetingChatQuickAction action, string? name)
    {
        if (_chat is not { } chat || Locked) return;
        var prompt = action.Prepare(chat.Scope, DateTimeOffset.Now, name);
        if (prompt.NeedsParticipantName)
        {
            if (await AskForTextAsync("Whose next steps?", "", "Participant name", "Prepare question") is { } participant) await PrepareAsync(action, participant);
            return;
        }
        if (!await chat.ApplyPreparedPromptAsync(prompt)) return;
        _isPreparedDraft = prompt.IsDraft;
        ComposerBox.Focus(FocusState.Programmatic);
        ComposerBox.SelectionStart = ComposerBox.Text.Length;
    }

    private async void Scope_Click(object sender, RoutedEventArgs e)
    {
        if (_chat is not { } chat) return;
        var dialog = new MeetingChatScopeDialog(chat.Scope, App.Library.History.LoadMeetingFolders(), chat.SourceChoices)
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && dialog.ChosenScope is { } scope) await chat.SetScopeAsync(scope);
    }
}
