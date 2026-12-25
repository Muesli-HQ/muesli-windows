using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.Themes;
using Windows.System;
using Windows.UI.Core;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>
/// macOS MeetingChatView (e4a58e1): the Chat page and, with <see cref="Docked"/>, the composer under the other
/// pages. State lives in the shared <see cref="MeetingChatCoordinator"/>; this view draws it and passes on what
/// the user does. This file has the frame: header, list of chats, and when to draw. The composer, the turns and
/// the pickers are in the files beside it.
/// </summary>
public sealed partial class MeetingChatView : UserControl
{
    private const double ReadingWidth = 752;

    private static MeetingChatCoordinator? Coordinator => App.MeetingChat;
    private readonly HashSet<Guid> _selectedChats = [];
    private MeetingChatScope _suggestedScope = MeetingChatScopePolicy.Empty;
    private MeetingChatCoordinator? _followed;
    private bool _attached;
    private bool _renderQueued;
    private bool _expanded;
    private bool _focusWithin;
    private bool _wasLocked;
    private bool _selectingChats;
    private int _overlays;
    private Guid? _selectionAnchor;
    private Guid? _shownSession;
    private string _indexSignature = "";

    public MeetingChatView()
    {
        InitializeComponent();
        _waitingTimer.Tick += (_, _) => UpdateWaitingLabel();
        Shimmer(SavingText);
        Loaded += OnLoaded;
        Unloaded += (_, _) => Detach();
        SizeChanged += (_, args) =>
        {
            TurnsHost.Width = IndexContent.Width = Math.Min(ReadingWidth, args.NewSize.Width);
        };
        ActualThemeChanged += (_, _) =>
        {
            // Rows built in code hold resolved brushes, so they are drawn again.
            _indexSignature = "";
            ClearTurns();
            QueueRender();
        };
        ComposerBox.GotFocus += (_, _) => RenderField();
        ComposerBox.LostFocus += (_, _) => RenderField();
        GotFocus += (_, _) => { if (!_focusWithin) { _focusWithin = true; QueueRender(); } };
        LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            var inside = XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && IsInside(focused);
            if (_focusWithin == inside) return;
            _focusWithin = inside;
            QueueRender();
        });
        foreach (var action in MeetingChatQuickActions.All)
        {
            var item = new MenuFlyoutItem { Text = action.Label() };
            item.Click += async (_, _) => await PrepareAsync(action, App.Settings.Load().UserName);
            SuggestedPromptsMenu.Items.Add(item);
        }
    }

    /// <summary>The composer under another page rather than the Chat page. Set in markup.</summary>
    public bool Docked { get; set; }

    /// <summary>What an unused docked draft is about: the meeting or folder on screen, or nothing.</summary>
    public void SuggestScope(MeetingChatScope scope)
    {
        _suggestedScope = scope;
        if (_attached) Coordinator?.PrepareContextualDraft(scope);
        QueueRender();
    }

    /// <summary>Starts or stops following the chat. A docked view stays loaded while the Chat page is open.</summary>
    public void SetActive(bool active)
    {
        Visibility = active && Coordinator is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!active) { Detach(); _expanded = false; }
        else if (IsLoaded) Attach();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Visibility == Visibility.Visible) Attach();
    }

    private void Attach()
    {
        if (_attached) return;
        _attached = true;
        _followed = Coordinator;
        App.MeetingChatReplaced += FollowReplacedChat;
        App.Settings.Changed += OnSettingsChanged;
        if (_followed is not { } chat) return;
        chat.Changed += QueueRender;
        _wasLocked = Locked;
        chat.PrepareContextualDraft(_suggestedScope);
        chat.RefreshForSourceChanges();
        _ = chat.RefreshChoicesAsync();
        Render();
        if (!Docked) FocusComposer();
    }

    private void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _waitingTimer.Stop();
        SuggestionsPopup.IsOpen = false;
        _selectingChats = false;
        _selectedChats.Clear();
        if (_followed is { } chat) chat.Changed -= QueueRender;
        _followed = null;
        App.MeetingChatReplaced -= FollowReplacedChat;
        App.Settings.Changed -= OnSettingsChanged;
    }

    private void FollowReplacedChat()
    {
        Detach();
        ClearTurns();
        _indexSignature = "";
        Attach();
    }

    private void OnSettingsChanged(object? sender, MuesliSettings settings) => DispatcherQueue.TryEnqueue(QueueRender);

    private bool Locked => Coordinator is null || Coordinator.IsBusy || Coordinator.IsUpdatingChat;

    /// <summary>macOS footerControlsDisabled: choices that would change the message being prepared.</summary>
    private bool ControlsDisabled => Locked || Coordinator!.IsPreparingFiles;

    /// <summary>A docked composer nobody is using is one line high.</summary>
    private bool IsCompact => Docked && Coordinator is { } chat && !_focusWithin && !_expanded && _overlays == 0 && chat.ComposerDraft.Length == 0
        && chat.ComposerFiles.Count == 0 && chat.ComposerMcp is null && !chat.IsPreparingFiles && !chat.IsBusy && chat.ErrorMessage is null;

    /// <summary>Changes arrive in bursts while an answer streams; each burst is drawn once.</summary>
    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _renderQueued = false;
            if (_attached) Render();
        });
    }

    private void Render()
    {
        if (Coordinator is not { } chat) return;
        var locked = Locked;
        if (_shownSession != chat.SelectedSessionId || (_wasLocked && !locked))
        {
            if (_shownSession != chat.SelectedSessionId) { _preparedIsDraft = false; _dismissedMention = null; _dismissedSkill = null; }
            _shownSession = chat.SelectedSessionId;
            // Back on an empty draft, it follows the page again.
            if (chat.SelectedSessionId is null) chat.PrepareContextualDraft(_suggestedScope);
        }
        _wasLocked = locked;

        var open = chat.SelectedSessionId is not null;
        var framed = Docked && _expanded;
        var showsConversation = Docked ? _expanded && (chat.Turns.Count > 0 || chat.IsLoadingConversation) : open;
        Header.Visibility = Show(Docked ? _expanded || (!IsCompact && open) : open);
        HeaderDivider.Visibility = Show(framed);
        BackGroup.Visibility = TitleText.Visibility = Show(!Docked);
        DockedTitle.Visibility = OpenFullButton.Visibility = Show(Docked);
        ExpandButton.Visibility = Show(Docked && (_expanded || open));
        ExpandIcon.Glyph = _expanded ? "\uE70D" : "\uE70E";
        SetName(ExpandButton, _expanded ? "Hide conversation" : "Show conversation", tooltip: true);
        TitleText.Text = chat.SelectedSession?.Title ?? "Chat";
        DockedSubtitle.Text = chat.SelectedSession?.Title ?? "";
        DockedSubtitle.Visibility = Show(open);
        NewChatButton.IsEnabled = !locked;

        IndexView.Visibility = Show(!Docked && !open);
        ConversationView.Visibility = Show(showsConversation);
        ConversationRow.Height = Docked ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ConversationView.MaxHeight = Docked ? 260 : double.PositiveInfinity;

        Surface.CornerRadius = new CornerRadius(framed ? 20 : 0);
        Surface.BorderThickness = new Thickness(framed ? 1 : 0);
        Surface.Margin = framed ? new Thickness(16, 12, 16, 12) : new Thickness(0);
        Surface.Background = Brush(framed ? "MuesliBackgroundDeepBrush" : "MuesliBackgroundBrush");

        if (!Docked && !open) RenderIndex(chat);
        RenderComposer(chat);
        if (showsConversation) RenderTurns(chat);
    }

    // ── Header ──────────────────────────────────────────────────────────────────────────────────

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Coordinator?.ShowIndex();
        FocusComposer();
    }

    private void OpenFull_Click(object sender, RoutedEventArgs e) => Shell?.OpenChat();

    private void AiSettings_Click(object sender, RoutedEventArgs e) => OpenAiSettings();

    private static void OpenAiSettings() => Shell?.OpenSettings("meetings");

    private void Expand_Click(object sender, RoutedEventArgs e) => SetExpanded(!_expanded);

    private void SetExpanded(bool expanded)
    {
        if (!Docked || _expanded == expanded) return;
        _expanded = expanded;
        _scrollToEnd |= expanded;
        QueueRender();
    }

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        if (Coordinator is not { } chat) return;
        chat.StartDraft();
        chat.PrepareContextualDraft(_suggestedScope);
        SetExpanded(false);
        FocusComposer();
    }

    private void HistoryFlyout_Opening(object sender, object e)
    {
        HistoryList.Children.Clear();
        if (Coordinator is not { } chat) return;
        HistoryEmpty.Visibility = Show(chat.Sessions.Count == 0);
        HistoryEmpty.Text = NoChatsText(chat);
        foreach (var session in chat.Sessions)
        {
            var selected = chat.SelectedSessionId == session.Id;
            var pending = chat.PendingMutation(session.Id);
            var text = new StackPanel { Spacing = 4 };
            text.Children.Add(Text(session.Title, 12, selected ? Primary : Secondary, maxLines: 2));
            text.Children.Add(Text(PendingLabel(pending) ?? MeetingChatFormat.MonthDay(session.UpdatedAt), 10, Tertiary));
            var row = Columns("*", "auto");
            Place(row, 0, text);
            if (pending is not null) Place(row, 1, WorkingRing());
            var button = PlainButton(row, stretch: true);
            button.Padding = new Thickness(10, 9, 10, 9);
            button.IsEnabled = pending is null;
            if (selected) button.Background = Brush("MuesliSurfaceRaisedBrush");
            SetName(button, session.Title);
            var id = session.Id;
            button.Click += (_, _) => { HistoryFlyout.Hide(); chat.SelectChat(id); SetExpanded(true); };
            button.ContextFlyout = ChatMenu(chat, session, [id], HistoryFlyout.Hide);
            HistoryList.Children.Add(button);
        }
    }

    // ── Recent chats ────────────────────────────────────────────────────────────────────────────

    private static string NoChatsText(MeetingChatCoordinator chat) => chat.IsPrivate
        ? "Privacy is on. Saved chats are hidden, and new chats are gone when you turn Privacy off or close Muesli."
        : "Your conversations will appear here.";

    private void RenderIndex(MeetingChatCoordinator chat)
    {
        var hadSelection = _selectedChats.Count > 0;
        _selectedChats.IntersectWith(chat.Sessions.Select(item => item.Id));
        if (chat.Sessions.Count == 0 || (hadSelection && _selectedChats.Count == 0)) _selectingChats = false;

        SuggestedPrompts.IsEnabled = !ControlsDisabled;
        RecentEmpty.Visibility = Show(chat.Sessions.Count == 0);
        RecentEmpty.Text = NoChatsText(chat);
        RecentHeader.Visibility = Show(chat.Sessions.Count > 0);
        SelectedCount.Text = _selectedChats.Count > 0 ? $"{_selectedChats.Count} selected" : "";
        DeleteSelectedButton.Visibility = Show(_selectedChats.Count > 0);
        DeleteSelectedButton.IsEnabled = _selectedChats.All(id => chat.PendingMutation(id) is null);
        SelectButton.Content = _selectingChats ? "Done" : "Select";

        var signature = string.Join('\n', chat.Sessions.Select(item => $"{item.Id}{item.Title}{item.UpdatedAt.Ticks}{chat.PendingMutation(item.Id)}{_selectedChats.Contains(item.Id)}")) + _selectingChats;
        if (signature == _indexSignature) return;
        _indexSignature = signature;
        RecentList.Children.Clear();
        foreach (var session in chat.Sessions)
        {
            var selected = _selectedChats.Contains(session.Id);
            var pending = chat.PendingMutation(session.Id);
            var row = Columns("auto", "*", "auto", "auto");
            Place(row, 0, Icon(selected ? "\uE73E" : _selectingChats ? "\uE739" : "\uE81C", 13, selected ? Brush("MuesliAccentTextBrush") : Secondary));
            Place(row, 1, Text(session.Title, 14, Primary, maxLines: 1));
            if (pending is not null) Place(row, 2, WorkingRing());
            Place(row, 3, Text(PendingLabel(pending) ?? MeetingChatFormat.MonthDay(session.UpdatedAt), 12, Tertiary));
            var button = PlainButton(row, stretch: true);
            button.Padding = new Thickness(8);
            button.IsEnabled = pending is null;
            if (selected) button.Background = Brush("MuesliAccentMutedBrush");
            SetName(button, session.Title + (selected ? ", selected" : ""));
            var id = session.Id;
            button.Click += (_, _) => ClickRecentChat(chat, id);
            button.ContextFlyout = ChatMenu(chat, session, selected ? [.. _selectedChats] : [id]);
            RecentList.Children.Add(button);
        }
    }

    /// <summary>A click opens the chat; with Ctrl, Shift or Select on, it selects one or a range.</summary>
    private void ClickRecentChat(MeetingChatCoordinator chat, Guid id)
    {
        var (control, shift) = (IsDown(VirtualKey.Control), IsDown(VirtualKey.Shift));
        if (!_selectingChats && !control && !shift)
        {
            chat.SelectChat(id);
            FocusComposer();
            return;
        }
        _selectingChats = true;
        var order = chat.Sessions.Select(item => item.Id).ToList();
        if (shift && _selectionAnchor is { } anchor && order.IndexOf(anchor) is >= 0 and var from)
        {
            var to = order.IndexOf(id);
            if (!control) _selectedChats.Clear();
            _selectedChats.UnionWith(order[Math.Min(from, to)..(Math.Max(from, to) + 1)].Where(item => chat.PendingMutation(item) is null));
        }
        else
        {
            if (!_selectedChats.Remove(id)) _selectedChats.Add(id);
            _selectionAnchor = id;
        }
        QueueRender();
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        _selectingChats = !_selectingChats;
        _selectedChats.Clear();
        _selectionAnchor = null;
        QueueRender();
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Coordinator is { } chat && _selectedChats.Count > 0) await DeleteAsync(chat, [.. _selectedChats]);
    }

    private MenuFlyout ChatMenu(MeetingChatCoordinator chat, MeetingChatSession session, IReadOnlyCollection<Guid> targets, Action? before = null)
    {
        var menu = new MenuFlyout();
        if (targets.Count == 1)
        {
            var rename = new MenuFlyoutItem { Text = "Rename…", Icon = new FontIcon { Glyph = "\uE70F" } };
            rename.Click += async (_, _) => { before?.Invoke(); await RenameAsync(chat, session); };
            menu.Items.Add(rename);
        }
        var delete = new MenuFlyoutItem
        {
            Text = targets.Count == 1 ? "Delete…" : $"Delete {targets.Count} chats…", Icon = new FontIcon { Glyph = "\uE74D" },
            IsEnabled = targets.All(id => chat.PendingMutation(id) is null)
        };
        delete.Click += async (_, _) => { before?.Invoke(); await DeleteAsync(chat, targets); };
        menu.Items.Add(delete);
        return menu;
    }

    private async Task RenameAsync(MeetingChatCoordinator chat, MeetingChatSession session)
    {
        var box = new TextBox { Text = session.Title, PlaceholderText = "Chat title", MaxLength = 200 };
        SetName(box, "Chat title");
        box.Loaded += (_, _) => box.SelectAll();
        if (await AskAsync("Rename chat", box, "Save", ContentDialogButton.Primary, () => box.Text.Trim().Length > 0, changed => box.TextChanged += (_, _) => changed()))
            await chat.RenameChatAsync(session.Id, box.Text.Trim());
    }

    private async Task DeleteAsync(MeetingChatCoordinator chat, IReadOnlyCollection<Guid> ids)
    {
        if (await AskAsync(ids.Count == 1 ? "Delete this chat?" : $"Delete {ids.Count} chats?",
                Text("The questions and answers are removed from this PC. Meetings and attached files are not changed.", 14, Primary),
                "Delete", ContentDialogButton.Close))
            await chat.DeleteChatsAsync(ids);
    }

    private static string? PendingLabel(MeetingChatPendingMutation? mutation) => mutation switch
    {
        MeetingChatPendingMutation.Renaming => "Renaming…",
        MeetingChatPendingMutation.Deleting => "Deleting…",
        _ => null
    };

    // ── Shared pieces ───────────────────────────────────────────────────────────────────────────

    private void Overlay_Opened(object? sender, object e) => _overlays++;

    private void Overlay_Closed(object? sender, object e) { _overlays = Math.Max(0, _overlays - 1); QueueRender(); }

    /// <summary>Shows a dialog and returns whether its main button was chosen.</summary>
    private async Task<bool> AskAsync(string title, object content, string primary, ContentDialogButton defaultButton,
        Func<bool>? isValid = null, Action<Action>? onChange = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = content, PrimaryButtonText = primary, CloseButtonText = "Cancel",
            DefaultButton = defaultButton, IsPrimaryButtonEnabled = isValid?.Invoke() ?? true
        };
        onChange?.Invoke(() => dialog.IsPrimaryButtonEnabled = isValid?.Invoke() ?? true);
        _overlays++;
        try { return await dialog.ShowInTurnAsync() == ContentDialogResult.Primary; }
        finally { Overlay_Closed(null, dialog); }
    }

    private static MainPage? Shell => (App.Window as MainWindow)?.ShellPage;

    private bool IsInside(DependencyObject? element)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element)) if (element == this) return true;
        return false;
    }

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private Brush Brush(string key) => ThemeBrushes.Get(key, ActualTheme);
    private Brush Primary => Brush("MuesliTextPrimaryBrush");
    private Brush Secondary => Brush("MuesliTextSecondaryBrush");
    private Brush Tertiary => Brush("MuesliTextTertiaryBrush");

    private static TextBlock Text(string text, double size, Brush brush, int maxLines = 0, bool selectable = false) => new()
    {
        Text = text, FontSize = size, Foreground = brush, TextWrapping = maxLines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap, MaxLines = maxLines,
        TextTrimming = maxLines == 0 ? TextTrimming.None : TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = selectable, VerticalAlignment = VerticalAlignment.Center
    };

    private static string DateAndTime(DateTimeOffset date) => HistoryFormat.DateAndTime(date.UtcDateTime);

    private static ProgressRing WorkingRing() =>
        new() { IsActive = true, Width = 14, Height = 14, MinWidth = 14, MinHeight = 14, VerticalAlignment = VerticalAlignment.Center };

    private static FontIcon Icon(string glyph, double size, Brush brush) => new() { Glyph = glyph, FontSize = size, Foreground = brush };

    private Button PlainButton(object content, bool stretch = false) => new()
    {
        Content = content, Style = (Style)Resources["ChatPlainButtonStyle"],
        HorizontalAlignment = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
        HorizontalContentAlignment = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Center
    };

    private StackPanel IconText(string glyph, string text, double size = 12)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(Icon(glyph, size, Secondary));
        panel.Children.Add(Text(text, size, Secondary));
        return panel;
    }

    private static Grid Columns(params string[] widths)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        foreach (var width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width == "auto" ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
        return grid;
    }

    private static void Place(Grid grid, int column, FrameworkElement element)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static void SetName(DependencyObject element, string name, bool tooltip = false)
    {
        AutomationProperties.SetName(element, name);
        if (tooltip) ToolTipService.SetToolTip(element, name);
    }
}
