using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Mcp;
using Muesli.Windows.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>The composer: text, the "/" and "@" menus, chips, attached files, and sending.</summary>
public sealed partial class MeetingChatView
{
    private const string ProviderPrompt = "Connect your meeting AI provider in AI Settings. Your question is saved here.";

    /// <summary>First pages and images of attached files, by content hash. A null entry has no preview.</summary>
    private static readonly Dictionary<string, BitmapImage?> Thumbnails = [];

    private const double FieldInset = 15;
    private const double CompactFieldInset = 5;

    private bool _syncingText;
    private bool _preparedIsDraft;
    private ChatSkill? _skill;
    private Guid _undoIdentity;
    private int _suggestionIndex;
    private object? _suggestionQuery;
    private MeetingChatMentionQuery? _dismissedMention;
    private ChatSkillQuery? _dismissedSkill;
    private IReadOnlyList<McpConnection> _connectionChoices = [];
    private bool _mentioning;
    private string _chipsSignature = "";
    private string _filesSignature = "";

    public void FocusComposer() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_attached) return;
        ComposerBox.Focus(FocusState.Programmatic);
        ComposerBox.SelectionStart = ComposerBox.Text.Length;
    });

    private void RenderComposer(MeetingChatCoordinator chat)
    {
        ErrorText.Text = chat.ErrorMessage ?? "";
        ErrorRow.Visibility = Show(chat.ErrorMessage is not null);
        ErrorSettingsButton.Visibility = Show(chat.ErrorMessage == ProviderPrompt);
        SavingText.Text = chat.Phase.Length == 0 ? "Saving question" : chat.Phase;
        SavingText.Visibility = Show(chat.IsSelectionActive && chat.ActiveTurnId is null);

        SyncText(chat);
        RenderChips(chat);
        RenderFiles(FilesList, chat.ComposerFiles, chat, ref _filesSignature);
        FilesScroll.Visibility = FilesNote.Visibility = Show(chat.ComposerFiles.Count > 0);
        PreparingFiles.Visibility = Show(chat.IsPreparingFiles);

        var disabled = ControlsDisabled;
        Footer.Visibility = Show(!IsCompact);
        RenderField();
        AddButton.IsEnabled = ModelButton.IsEnabled = !disabled;
        var scope = ScopeLabel(chat);
        ToolTipService.SetToolTip(AddButton, "Add files, choose meeting context, or use an MCP connection. Current context: " + scope);
        // Attached meetings already have chips, so only their dates are repeated here.
        var dates = MeetingChatScopePresentation.DateLabel(chat.Scope);
        ScopeText.Text = AttachedIds(chat) is not null ? dates ?? "" : string.Join(" · ", new[] { scope, dates }.OfType<string>());
        ToolTipService.SetToolTip(ScopeText, ScopeText.Text);
        RenderModel();

        StopButton.Visibility = Show(chat.IsBusy);
        SendButton.Visibility = Show(!chat.IsBusy);
        SteerButton.Visibility = Show(chat.CanSteerSelection && chat.ComposerDraft.Trim().Length > 0);
        SendButton.IsEnabled = !disabled && (chat.ComposerDraft.Trim().Length > 0 || chat.ComposerFiles.Count > 0);
        RenderSuggestions(chat);
    }

    private void RenderField()
    {
        var focused = ComposerBox.FocusState != FocusState.Unfocused;
        var border = focused ? 2 : 1;
        var vertical = (IsCompact ? CompactFieldInset : FieldInset) - border;
        Field.BorderBrush = Brush(focused ? "MuesliAccentTextBrush" : "MuesliBorderBrush");
        Field.BorderThickness = new Thickness(border);
        Field.Padding = new Thickness(FieldInset - border, vertical, FieldInset - border, vertical);
    }

    private void RenderModel()
    {
        var settings = App.Settings.Load();
        var provider = MeetingSummaryModels.Provider(settings);
        var model = MeetingSummaryModels.Model(settings);
        var effort = MeetingSummaryModels.Effort(settings);
        var chosen = settings.ClaudeCodeModel.Trim();
        if (provider == SummaryProviderDisclosure.ClaudeCode)
            model = chosen.Length == 0 ? "" : ClaudeCodeSummarizer.Models.FirstOrDefault(item => item.Id == chosen).Label ?? chosen;
        ModelText.Text = !MeetingSummaryService.IsModelProvider(provider) ? "Choose an AI provider"
            : (model.Length > 0 ? model : MeetingChatCoordinator.ProviderLabel(provider))
              + (effort is null ? "" : " · " + ReasoningEffortPolicy.Label(effort));
        SetName(ModelButton, "AI model and thinking level: " + ModelText.Text);
    }

    private static IReadOnlyList<string>? AttachedIds(MeetingChatCoordinator chat) =>
        chat.Scope.Selection.Kind == MeetingChatSelectionKind.Meetings ? chat.Scope.Selection.Ids : null;

    private static string ScopeLabel(MeetingChatCoordinator chat) => MeetingChatScopePresentation.ScopeLabel(chat.Scope, chat.IsGeneralChat,
        id => App.Library.History.LoadMeetingFolders().FirstOrDefault(item => item.Id == id)?.Name, chat.SourceChoices);

    // ── Text ────────────────────────────────────────────────────────────────────────────────────

    // A TextBox separates lines with a carriage return; drafts and prompts use a line feed. Both are one character.
    private static string ToBox(string text) => text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
    private static string FromBox(string text) => text.Replace('\r', '\n');

    /// <summary>Shows the draft. A skill tag at its start is drawn as a chip, and only the text after it is edited.</summary>
    private void SyncText(MeetingChatCoordinator chat, int? caret = null)
    {
        var composed = ChatComposerText.From(chat.ComposerDraft, chat.Skills);
        _skill = composed.Skill;
        var text = ToBox(composed.Text);
        if (ComposerBox.Text != text)
        {
            var end = ComposerBox.Text.Length - ComposerBox.SelectionStart;
            _syncingText = true;
            ComposerBox.Text = text;
            _syncingText = false;
            ComposerBox.SelectionStart = Math.Clamp(text.Length - end, 0, text.Length);
        }
        if (caret is { } position) ComposerBox.SelectionStart = Math.Clamp(position, 0, text.Length);
        if (_undoIdentity == chat.ComposerUndoIdentity) return;
        _undoIdentity = chat.ComposerUndoIdentity;
        ComposerBox.ClearUndoRedoHistory();
    }

    // TextChanging runs before the new text is drawn, so a queued render never puts back an older draft.
    private void ComposerBox_TextChanging(TextBox sender, TextBoxTextChangingEventArgs args)
    {
        if (_syncingText || !args.IsContentChanging || Coordinator is not { } chat) return;
        _dismissedMention = null;
        chat.EditComposerDraft(new ChatComposerText(_skill, FromBox(sender.Text)).Draft, _suggestedScope);
    }

    private void ComposerBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (Coordinator is { } chat && _attached && !_syncingText) RenderSuggestions(chat);
    }

    private void SetDraft(MeetingChatCoordinator chat, string text, int caret, ChatSkill? skill)
    {
        chat.EditComposerDraft(new ChatComposerText(skill, FromBox(text)).Draft, _suggestedScope);
        SyncText(chat, caret);
        ComposerBox.Focus(FocusState.Programmatic);
        QueueRender();
    }

    private void ComposerBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Coordinator is not { } chat) return;
        var enter = e.Key == VirtualKey.Enter && !IsDown(VirtualKey.Shift);
        if (_suggestions.Count > 0 && (enter || e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.Tab))
        {
            if (e.Key == VirtualKey.Up) _suggestionIndex = Math.Max(0, _suggestionIndex - 1);
            else if (e.Key == VirtualKey.Down) _suggestionIndex = Math.Min(_suggestions.Count - 1, _suggestionIndex + 1);
            else _suggestions[_suggestionIndex].Choose();
            e.Handled = true;
            RenderSuggestions(chat);
        }
        else if (e.Key == VirtualKey.Escape && SuggestionsPopup.IsOpen)
        {
            (_dismissedSkill, _dismissedMention) = (CurrentSkillQuery(chat) ?? _dismissedSkill, CurrentMention() ?? _dismissedMention);
            e.Handled = true;
            RenderSuggestions(chat);
        }
        else if (enter)
        {
            e.Handled = true;
            Send();
        }
        else if (e.Key == VirtualKey.Back && _skill is not null && ComposerBox is { SelectionStart: 0, SelectionLength: 0 })
        {
            e.Handled = true;
            SetDraft(chat, ComposerBox.Text, 0, null);
        }
    }

    // ── "/" and "@" menus ───────────────────────────────────────────────────────────────────────

    private sealed record Suggestion(string Key, FrameworkElement Row, string Name, string? Tip, Action Choose, MenuFlyout? Menu = null, FrameworkElement? ChosenMark = null);

    private List<Suggestion> _suggestions = [];
    private string _suggestionsSignature = "";

    private ChatSkillQuery? CurrentSkillQuery(MeetingChatCoordinator chat) =>
        !chat.IsUpdatingChat && _focusWithin && ChatSkillQuery.Find(ComposerBox.Text, ComposerBox.SelectionStart, ComposerBox.SelectionLength) is { } query
        && query != _dismissedSkill ? query : null;

    private MeetingChatMentionQuery? CurrentMention() =>
        !Locked && _focusWithin && MeetingChatMentionQuery.Find(ComposerBox.Text, ComposerBox.SelectionStart, ComposerBox.SelectionLength) is { } mention
        && mention != _dismissedMention && !IsChosenConnection(mention) ? mention : null;

    // The box shows the draft without its skill tag, and a choice is placed in the whole draft.
    private int DraftOffset(MeetingChatCoordinator chat) => chat.ComposerDraft.Length - ComposerBox.Text.Length;

    private bool IsChosenConnection(MeetingChatMentionQuery mention) => Coordinator is { ComposerMcp.InlineStart: { } start } chat && start == mention.Start + DraftOffset(chat);

    /// <summary>Reads the usable connections each time the @ menu opens. A failure only leaves them out of the menu.</summary>
    private async Task LoadConnectionChoicesAsync()
    {
        try { _connectionChoices = (await Task.Run(App.McpConnections.Store.Inventory)).Connections.Where(item => item.CanUse).ToList(); }
        catch (Exception exception)
        {
            _connectionChoices = [];
            App.LogMcp("Connections could not be listed. type=" + exception.GetType().Name);
        }
        QueueRender();
    }

    private void RenderSuggestions(MeetingChatCoordinator chat)
    {
        var skillQuery = CurrentSkillQuery(chat);
        var mention = skillQuery is null ? CurrentMention() : null;
        if (mention is not null && !_mentioning) _ = LoadConnectionChoicesAsync();
        _mentioning = mention is not null;
        object? query = (object?)skillQuery ?? mention;
        if (!Equals(query, _suggestionQuery)) _suggestionIndex = 0;
        _suggestionQuery = query;
        if (query is null)
        {
            _suggestions = [];
            _suggestionsSignature = "";
            SuggestionsPopup.IsOpen = false;
            return;
        }

        var signature = $"{query}|{ActualTheme}|{chat.SourceChoices.Count}|{chat.Skills.Count}|{chat.Scope}|{string.Join(',', AttachedIds(chat) ?? [])}|{chat.ComposerMcp?.Name}|{string.Join(',', _connectionChoices.Select(item => item.Revision))}";
        if (signature != _suggestionsSignature)
        {
            _suggestionsSignature = signature;
            _suggestions = skillQuery is not null ? SkillSuggestions(chat, skillQuery) : MentionSuggestions(chat, mention!);
            SuggestionsList.Children.Clear();
            foreach (var suggestion in _suggestions)
            {
                var button = PlainButton(suggestion.Row, stretch: true);
                button.Padding = new Thickness(8, 0, 8, 0);
                button.MinHeight = 0;
                button.Height = skillQuery is not null ? SkillRowHeight : MentionRowHeight;
                button.IsTabStop = button.AllowFocusOnInteraction = false;
                button.ContextFlyout = suggestion.Menu;
                SetName(button, suggestion.Name);
                if (suggestion.Tip is { } tip) ToolTipService.SetToolTip(button, tip);
                button.Click += (_, _) => suggestion.Choose();
                SuggestionsList.Children.Add(button);
            }
        }
        for (var index = 0; index < _suggestions.Count; index++)
            if (_suggestions[index].ChosenMark is { } mark) mark.Visibility = Show(index == _suggestionIndex);
        for (var index = 0; index < SuggestionsList.Children.Count; index++)
            ((Button)SuggestionsList.Children[index]).Background = index == _suggestionIndex ? Brush("MuesliSelectedBrush") : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (_suggestionIndex < SuggestionsList.Children.Count) SuggestionsList.Children[_suggestionIndex].StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });

        MentionHeader.Visibility = Show(mention is not null);
        SkillActions.Visibility = Show(skillQuery is not null);
        SuggestionsScroll.MaxHeight = skillQuery is not null ? VisibleRows(5, SkillRowHeight) : VisibleRows(3, MentionRowHeight);
        SuggestionsScroll.Visibility = Show(_suggestions.Count > 0);
        SuggestionsEmpty.Visibility = Show(_suggestions.Count == 0);
        SuggestionsEmpty.Text = mention is null ? "No matching skills" : $"No meetings or connections match “{mention.Query}”.";
        MentionNote.Visibility = Show(mention is not null && _suggestions.Any(item => !item.Key.StartsWith(McpKey, StringComparison.Ordinal)) && AttachedIds(chat) is null);
        SuggestionsCard.Width = skillQuery is not null ? 248 : Math.Max(280, Field.ActualWidth);
        SuggestionsPopup.IsOpen = true;
    }

    private const double SkillRowHeight = 28;
    private const double MentionRowHeight = 52;

    private double VisibleRows(int rows, double height) => rows * (height + SuggestionsList.Spacing) - SuggestionsList.Spacing;

    private List<Suggestion> SkillSuggestions(MeetingChatCoordinator chat, ChatSkillQuery query) => query.Matches(chat.Skills).Select(skill =>
    {
        var row = Columns("auto", "*", "auto", "auto");
        var chosenMark = Icon("\uE751", 11, Secondary);
        Place(row, 0, Icon(skill.Glyph, 12, Brush("MuesliAccentTextBrush")));
        Place(row, 3, chosenMark);
        Place(row, 1, Text(skill.Title, 13, Primary, maxLines: 1));
        if (skill.IsPersonal) Place(row, 2, Text("Personal", 11, Tertiary));
        var menu = new MenuFlyout();
        var duplicate = new MenuFlyoutItem { Text = "Duplicate…" };
        duplicate.Click += async (_, _) => await EditSkillAsync(new ChatSkillDraft(null, skill.Title + " copy", skill.Instructions));
        menu.Items.Add(duplicate);
        if (skill.TemplateId is { } templateId)
        {
            var edit = new MenuFlyoutItem { Text = "Edit…" };
            edit.Click += async (_, _) => await EditSkillAsync(new ChatSkillDraft(templateId, skill.Title, skill.Instructions));
            menu.Items.Add(edit);
        }
        return new Suggestion(skill.Id, row, "Use skill: " + skill.Title, skill.Summary, () => ChooseSkill(chat, skill), menu, chosenMark);
    }).ToList();

    /// <summary>Puts the skill in front of the message. It never sends anything.</summary>
    private void ChooseSkill(MeetingChatCoordinator chat, ChatSkill skill)
    {
        var text = CurrentSkillQuery(chat) is { } query ? query.RemovingFrom(ComposerBox.Text) : ComposerBox.Text;
        _dismissedSkill = null;
        SetDraft(chat, text.TrimStart(), text.TrimStart().Length, skill);
    }

    private List<Suggestion> MentionSuggestions(MeetingChatCoordinator chat, MeetingChatMentionQuery mention)
    {
        var connections = _connectionChoices.Where(item => mention.Query.Length == 0 || item.Name.Contains(mention.Query, StringComparison.CurrentCultureIgnoreCase)).Select(connection =>
        {
            var row = Columns("auto", "*", "auto");
            Place(row, 0, Icon("\uEA86", 14, Secondary));
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(Text(connection.Name, 13, Primary, maxLines: 1));
            text.Children.Add(Text("MCP connection · " + connection.Destination, 12, Secondary, maxLines: 1));
            Place(row, 1, text);
            if (chat.ComposerMcp?.Name == connection.Name) Place(row, 2, Icon("\uE73E", 12, Secondary));
            return new Suggestion(McpKey + connection.Name, row, $"Use MCP connection {connection.Name}", ToolNames(connection), () => ChooseConnection(chat, connection, mention));
        });
        var attached = AttachedIds(chat) ?? [];
        return connections.Concat(chat.SourceChoices.Where(item => mention.Query.Length == 0 || item.Title.Contains(mention.Query, StringComparison.CurrentCultureIgnoreCase)).Take(50).Select(meeting =>
        {
            var row = Columns("auto", "*", "auto");
            var date = MeetingBrowser.Day(meeting.StartDate.LocalDateTime, CultureInfo.CurrentCulture);
            Place(row, 0, Icon("\uE8A5", 14, Secondary));
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(Text(meeting.Title, 13, Primary, maxLines: 1));
            text.Children.Add(Text(date, 12, Secondary, maxLines: 1));
            Place(row, 1, text);
            if (attached.Contains(meeting.Id)) Place(row, 2, Icon("\uE73E", 12, Secondary));
            return new Suggestion(meeting.Id, row, $"Attach {meeting.Title}, {date}", null, () => AttachMeeting(chat, meeting.Id, mention));
        })).ToList();
    }

    private const string McpKey = "mcp:";

    private static string ToolNames(McpConnection connection) => string.Join(", ", connection.Tools.Select(tool => tool.Name));

    /// <summary>Puts "@name" in the text. Picking it here is what allows the connection; typing the same text is not.</summary>
    private void ChooseConnection(MeetingChatCoordinator chat, McpConnection connection, MeetingChatMentionQuery mention)
    {
        if (CurrentMention() != mention) return;
        var box = ComposerBox.Text;
        var selection = new MeetingChatMcpSelection(connection.Name, connection.Revision) { InlineStart = mention.Start + DraftOffset(chat) };
        var after = box[(mention.Start + mention.Length)..];
        var space = after.Length > 0 && char.IsWhiteSpace(after[0]) ? "" : " ";
        SetDraft(chat, box[..mention.Start] + selection.Token + space + after, mention.Start + selection.Token.Length + 1, _skill);
        chat.ComposerMcp = selection;
    }

    private async void AttachMeeting(MeetingChatCoordinator chat, string meetingId, MeetingChatMentionQuery mention)
    {
        var (original, box) = (chat.ComposerDraft, ComposerBox.Text);
        if (!await chat.AddMeetingToScopeAsync(meetingId)) return;
        _dismissedMention = null;
        // Text typed while the meeting was being attached stays as it is.
        if (chat.ComposerDraft == original) SetDraft(chat, mention.RemovingFrom(box), mention.Start, _skill);
        else ComposerBox.Focus(FocusState.Programmatic);
    }

    private async void NewSkill_Click(object sender, RoutedEventArgs e) =>
        await EditSkillAsync(new ChatSkillDraft(null, Coordinator is { } chat ? CurrentSkillQuery(chat)?.Query ?? "" : "", ""));

    private async void ImportSkill_Click(object sender, RoutedEventArgs e)
    {
        if (Coordinator is not { } chat) return;
        SuggestionsPopup.IsOpen = false;
        if (await App.FilePickers.PickOpenFileAsync(new FilePickerRequest("Import a skill", [".md"])) is not { } picked) return;
        ChatSkillDraft draft;
        try { draft = await Task.Run(() => ChatSkillDraft.Import(picked.Path)); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { chat.ErrorMessage = error.Message; return; }
        await EditSkillAsync(draft);
    }

    /// <summary>macOS skill editor. A skill is a meeting template, so it is available in both places.</summary>
    private async Task EditSkillAsync(ChatSkillDraft draft)
    {
        if (Coordinator is not { } chat) return;
        var text = CurrentSkillQuery(chat) is { } query ? query.RemovingFrom(ComposerBox.Text) : ComposerBox.Text;
        SuggestionsPopup.IsOpen = false;
        var name = new TextBox { Header = "Name", Text = draft.Name, MaxLength = 80 };
        var prompt = new TextBox { Header = "Instructions", Text = draft.Prompt, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 260 };
        ScrollViewer.SetVerticalScrollBarVisibility(prompt, ScrollBarVisibility.Auto);
        var problem = Text("", 12, Brush("MuesliWarningTextBrush"));
        var body = new StackPanel { Spacing = 12, Width = 460 };
        foreach (var element in new UIElement[] { Text(draft.ImportNote ?? "Available in Chat and meeting summaries.", 13, Secondary), name, prompt, problem }) body.Children.Add(element);
        string? Problem()
        {
            var entered = name.Text.Trim();
            if (entered.Length == 0 || prompt.Text.Trim().Length == 0) return "";
            if (MeetingSummaryService.IsBuiltInTemplate(entered)) return "Built-in template names are reserved. Choose another name.";
            return App.Library.LoadMeetingTemplates().Any(item => item.Id != draft.EditId && string.Equals(item.Name, entered, StringComparison.OrdinalIgnoreCase))
                ? "A template with that name already exists." : null;
        }
        if (!await AskAsync(draft.EditId is null ? "New skill" : "Edit skill", body, "Save", ContentDialogButton.None,
                () => { var found = Problem(); problem.Text = found ?? ""; return found is null; },
                changed => { name.TextChanged += (_, _) => changed(); prompt.TextChanged += (_, _) => changed(); })) return;
        var templates = App.Library.LoadMeetingTemplates().ToList();
        var index = templates.FindIndex(item => item.Id == draft.EditId);
        // The slug of the id is the skill's tag, so the id is made of characters a tag can hold.
        var saved = new PersistedMeetingTemplate
        {
            Id = index >= 0 ? templates[index].Id : $"template_{Guid.NewGuid():N}", Name = name.Text.Trim(), Prompt = FromBox(prompt.Text).Trim(),
            Icon = index >= 0 ? templates[index].Icon : "square.and.pencil"
        };
        if (index >= 0) templates[index] = saved; else templates.Add(saved);
        App.Library.SaveMeetingTemplates(templates);
        if (chat.Skills.FirstOrDefault(item => item.IsPersonal && item.Title == saved.Name) is { } skill) SetDraft(chat, text.TrimStart(), text.TrimStart().Length, skill);
    }

    // ── Chips and files ─────────────────────────────────────────────────────────────────────────

    private void RenderChips(MeetingChatCoordinator chat)
    {
        // The meeting on screen already has its title above, so it gets no chip.
        var open = Docked && _suggestedScope.Selection is { Kind: MeetingChatSelectionKind.Meetings, Ids: [var id] } ? id : null;
        var chips = (AttachedIds(chat) ?? []).Where(item => item != open)
            .Select(item => (Id: item, Title: chat.SourceChoices.FirstOrDefault(source => source.Id == item)?.Title ?? "Unavailable meeting")).ToList();
        // macOS marks an @ choice in the text itself. A text box cannot, so here every choice has a chip.
        var connection = chat.ComposerMcp?.Name;
        ChipsScroll.Visibility = Show(chips.Count > 0 || _skill is not null || connection is not null);
        var signature = $"{_skill?.Id}|{connection}|{Locked}|{ActualTheme}|{string.Join('|', chips)}";
        if (signature == _chipsSignature) return;
        _chipsSignature = signature;
        ChipsList.Children.Clear();
        if (_skill is { } skill)
            ChipsList.Children.Add(Chip(skill.Glyph, skill.Title, "Remove skill " + skill.Title, true, () => SetDraft(chat, ComposerBox.Text, ComposerBox.SelectionStart, null)));
        if (connection is not null)
            ChipsList.Children.Add(Chip("\uEA86", connection, $"Remove MCP connection {connection} from this message", !Locked, () => chat.ComposerMcp = null));
        foreach (var chip in chips)
            ChipsList.Children.Add(Chip("\uE8A5", chip.Title, $"Remove {chip.Title} from context", !Locked, async () => await chat.RemoveMeetingFromScopeAsync(chip.Id)));
    }

    private Button Chip(string glyph, string title, string action, bool enabled, Action remove)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(Icon(glyph, 12, Brush("MuesliAccentTextBrush")));
        var label = Text(title, 12, Primary, maxLines: 1);
        label.MaxWidth = 220;
        content.Children.Add(label);
        content.Children.Add(Icon("\uE711", 9, Secondary));
        var button = PlainButton(content);
        button.Background = Brush("MuesliSelectedBrush");
        button.CornerRadius = new CornerRadius(12);
        button.IsEnabled = enabled;
        button.Click += (_, _) => remove();
        SetName(button, action, tooltip: true);
        return button;
    }

    private void RenderFiles(StackPanel host, IReadOnlyList<ChatFileReference> files, MeetingChatCoordinator chat, ref string signature)
    {
        var current = $"{ControlsDisabled}|{ActualTheme}|{string.Join('|', files.Select(file => file.Id))}";
        if (current == signature) return;
        signature = current;
        host.Children.Clear();
        foreach (var file in files) host.Children.Add(FilePreview(file, () => _ = chat.RemoveFileAsync(file.Id)));
    }

    /// <summary>An attached file. Clicking it opens the original; nothing is copied.</summary>
    private Grid FilePreview(ChatFileReference file, Action? remove)
    {
        var visual = file.Kind is ChatFileKind.Image or ChatFileKind.Pdf;
        var content = new StackPanel { Spacing = 6, Width = visual ? 128 : 180 };
        if (visual)
        {
            var picture = new Image { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, Height = 84 };
            var frame = new Border { Height = 84, CornerRadius = new CornerRadius(6), Background = Brush("MuesliBackgroundBrush"), Child = picture };
            content.Children.Add(frame);
            _ = LoadThumbnailAsync(file, picture, frame);
        }
        var label = Columns("auto", "*");
        label.ColumnSpacing = 6;
        Place(label, 0, Icon(FileGlyph(file.Kind), 12, Secondary));
        Place(label, 1, Text(file.Name, 12, Primary, maxLines: 1));
        content.Children.Add(label);
        var open = PlainButton(content);
        open.Background = Brush("MuesliBackgroundDeepBrush");
        open.Padding = new Thickness(8);
        SetName(open, "Open " + file.Name, tooltip: true);
        open.Click += (_, _) => OpenFile(file);
        var card = new Grid();
        card.Children.Add(open);
        if (remove is null) return card;
        var close = PlainButton(Icon("\uE711", 9, Primary));
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(4);
        close.Padding = new Thickness(6);
        close.Background = Brush("MuesliBackgroundRaisedBrush");
        close.IsEnabled = !ControlsDisabled;
        close.Click += (_, _) => remove();
        SetName(close, "Remove " + file.Name, tooltip: true);
        card.Children.Add(close);
        return card;
    }

    private static string FileGlyph(ChatFileKind kind) => kind switch { ChatFileKind.Image => "\uEB9F", ChatFileKind.Pdf => "\uEA90", _ => "\uE8A5" };

    private async Task LoadThumbnailAsync(ChatFileReference file, Image picture, Border frame)
    {
        if (!Thumbnails.TryGetValue(file.Id, out var image))
        {
            try
            {
                var bytes = await Task.Run(async () =>
                {
                    if (file.Kind == ChatFileKind.Image) return await App.ChatMedia.ReadImageAsync(file.Path, 320, default);
                    using var document = await App.ChatMedia.OpenPdfAsync(file.Path, default);
                    return await document.RenderAsync(1, 320, default);
                });
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
                stream.Seek(0);
                image = new BitmapImage();
                await image.SetSourceAsync(stream);
            }
            // A moved or unreadable file simply has no picture; asking about it reports the reason.
            catch (Exception) { image = null; }
            if (Thumbnails.Count >= 64) Thumbnails.Clear();
            if (image is not null) Thumbnails[file.Id] = image;
        }
        if (image is not null) picture.Source = image;
        else frame.Child = Icon(FileGlyph(file.Kind), 24, Tertiary);
    }

    private void OpenFile(ChatFileReference file)
    {
        if (Coordinator is not { } chat) return;
        if (!File.Exists(file.Path)) { chat.ErrorMessage = $"{file.Name} was moved or deleted. Attach it again to use it."; return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file.Path) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { chat.ErrorMessage = $"No app on this PC could open {file.Name}."; }
    }

    private async void AttachFiles_Click(object sender, RoutedEventArgs e)
    {
        if (Coordinator is not { } chat) return;
        var session = chat.SelectedSessionId;
        var files = await App.FilePickers.PickOpenFilesAsync(new FilePickerRequest("Attach files", ChatFileReader.Extensions));
        if (files.Count > 0 && chat.SelectedSessionId == session) await AttachAsync(chat, files.Select(file => file.Path).ToList());
    }

    private async Task AttachAsync(MeetingChatCoordinator chat, IReadOnlyList<string> paths)
    {
        var session = chat.SelectedSessionId;
        await chat.AttachFilesAsync(paths);
        if (chat.SelectedSessionId == session) FocusComposer();
    }

    private void Field_DragOver(object sender, DragEventArgs e)
    {
        if (ControlsDisabled || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Link;
        e.DragUIOverride.Caption = "Attach";
        e.Handled = true;
    }

    private async void Field_Drop(object sender, DragEventArgs e)
    {
        if (Coordinator is not { } chat || ControlsDisabled || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.Handled = true;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.OfType<StorageFile>().Select(file => file.Path).Where(path => path.Length > 0).ToList();
        if (paths.Count > 0) await AttachAsync(chat, paths);
    }

    // ── Sending ─────────────────────────────────────────────────────────────────────────────────

    private void Send_Click(object sender, RoutedEventArgs e) => Send();

    private void Stop_Click(object sender, RoutedEventArgs e) => Coordinator?.Stop();

    private async void Send()
    {
        if (Coordinator is not { } chat) return;
        if (chat.IsBusy)
        {
            if (chat.CanSteerSelection && chat.ComposerDraft.Trim().Length > 0 && !await chat.SteerAsync(chat.ComposerDraft))
                chat.ErrorMessage = "This update could not be added. Your draft is still here.";
            return;
        }
        if (ControlsDisabled || (chat.ComposerDraft.Trim().Length == 0 && chat.ComposerFiles.Count == 0)) return;
        var settings = App.Settings.Load();
        if (!ChatProviders.CanUse(settings, MeetingSummaryModels.Provider(settings))) { chat.ErrorMessage = ProviderPrompt; return; }
        if (ChatSkillInvocation.Parse(chat.ComposerDraft, chat.Skills) is { } invocation)
        {
            if (invocation.Skill.RequiresQuery && invocation.Prompt.Length == 0)
            {
                chat.ErrorMessage = "Add a project or topic after the skill.";
                FocusComposer();
                return;
            }
        }
        else if (chat.ComposerDraft.TrimStart().StartsWith("$" + ChatSkill.TemplatePrefix, StringComparison.Ordinal))
        {
            chat.ErrorMessage = "This template is no longer available. Choose another skill or remove its tag.";
            return;
        }
        var isDraft = _preparedIsDraft;
        _preparedIsDraft = false;
        SetExpanded(true);
        _scrollToEnd = true;
        await chat.SendAsync(chat.ComposerDraft, isDraft);
    }

    private async Task PrepareAsync(MeetingChatQuickAction action, string? name)
    {
        if (Coordinator is not { } chat || ControlsDisabled) return;
        // The recap's dates need meetings to apply to; the other prompts leave a general chat general.
        var prompt = action.Prepare(action == MeetingChatQuickAction.WeeklyRecap ? chat.LookupScope : chat.Scope, DateTimeOffset.Now, name);
        if (prompt.NeedsParticipantName)
        {
            var box = new TextBox { PlaceholderText = "Participant name" };
            SetName(box, "Participant name");
            if (await AskAsync("Whose next steps?", box, "Prepare question", ContentDialogButton.Primary, () => box.Text.Trim().Length > 0,
                    changed => box.TextChanged += (_, _) => changed())) await PrepareAsync(action, box.Text);
            return;
        }
        if (!await chat.ApplyPreparedPromptAsync(prompt)) return;
        _preparedIsDraft = prompt.IsDraft;
        SyncText(chat);
        FocusComposer();
    }
}
