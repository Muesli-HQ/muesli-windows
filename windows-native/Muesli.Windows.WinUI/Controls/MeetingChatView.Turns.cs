using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>The conversation: questions, live progress, answers and their sources.</summary>
public sealed partial class MeetingChatView
{
    /// <summary>One turn on screen. Each part is rebuilt only when what it shows changes, so an open list or a
    /// text selection elsewhere survives while an answer streams.</summary>
    private sealed class TurnRow
    {
        public StackPanel Root { get; }
        public StackPanel Answer { get; } = new() { Spacing = 14 };
        public HoverActions AnswerActions { get; }
        private readonly StackPanel _question = new() { Spacing = 14 };
        private readonly Dictionary<string, (Border Host, string? Signature)> _parts = [];

        public TurnRow()
        {
            AnswerActions = new HoverActions(Answer, HorizontalAlignment.Left);
            Root = new StackPanel { Spacing = 20, Children = { _question, AnswerActions.Host } };
        }

        public void SetQuestion(string part, string? signature, Func<UIElement?> build) => Set(_question, part, signature, build);

        public void Set(string part, string? signature, Func<UIElement?> build) => Set(Answer, part, signature, build);

        private void Set(StackPanel panel, string part, string? signature, Func<UIElement?> build)
        {
            if (!_parts.TryGetValue(part, out var current))
            {
                current = (new Border { Visibility = Visibility.Collapsed }, null);
                _parts[part] = current;
                panel.Children.Add(current.Host);
            }
            if (current.Signature == signature) return;
            current.Host.Child = signature is null ? null : build();
            current.Host.Visibility = Show(current.Host.Child is not null);
            _parts[part] = (current.Host, signature);
        }
    }

    private readonly DispatcherTimer _waitingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<Guid, TurnRow> _rows = [];
    private readonly HashSet<string> _openDisclosures = [];
    private IReadOnlyList<string> _phrases = MeetingChatWaitingStatus.Phrases;
    private DateTimeOffset _phaseStartedAt = DateTimeOffset.Now;
    private string _phase = "";
    private TextBlock? _waitingLabel;
    private Guid? _renderedSession;
    private bool _scrollToEnd;
    private bool _atEnd = true;
    private bool _wasLive;

    private void ClearTurns()
    {
        _rows.Clear();
        TurnsHost.Children.Clear();
    }

    private void RenderTurns(MeetingChatCoordinator chat)
    {
        if (_renderedSession != chat.SelectedSessionId)
        {
            _renderedSession = chat.SelectedSessionId;
            _scrollToEnd = true;
            ClearTurns();
        }
        if (chat.IsLoadingConversation)
        {
            if (TurnsHost.Children.Count == 0)
                TurnsHost.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, Children = { WorkingRing(), Text("Loading conversation…", 13, Secondary) }
                });
            return;
        }

        var phase = chat.Phase.Length == 0 ? "Preparing answer" : chat.Phase;
        if (phase != _phase) (_phase, _phaseStartedAt, _phrases) = (phase, DateTimeOffset.Now, [.. MeetingChatWaitingStatus.Phrases.OrderBy(_ => Random.Shared.Next())]);
        _waitingLabel = null;
        var turns = chat.Turns;
        for (var index = 0; index < turns.Count; index++)
        {
            var turn = turns[index];
            if (!_rows.TryGetValue(turn.Id, out var row)) _rows[turn.Id] = row = new TurnRow();
            var scopeChanged = index == 0 ? !turn.Scope.Equals(chat.Scope) : !turns[index - 1].Scope.Equals(turn.Scope);
            RenderTurn(chat, turn, row, scopeChanged);
        }
        var wanted = turns.Select(turn => (UIElement)_rows[turn.Id].Root).ToList();
        if (!TurnsHost.Children.SequenceEqual(wanted))
        {
            TurnsHost.Children.Clear();
            foreach (var element in wanted) TurnsHost.Children.Add(element);
        }

        if (_waitingLabel is null) _waitingTimer.Stop();
        else { UpdateWaitingLabel(); _waitingTimer.Start(); }
        var live = chat.IsSelectionActive;
        if (_scrollToEnd || (_atEnd && (live || _wasLive))) ScrollToEnd();
        _wasLive = live;
    }

    // Follows a streaming answer only while the end is in view; scrolling up stops it.
    private void ConversationView_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        _atEnd = ConversationView.VerticalOffset >= ConversationView.ScrollableHeight - 24;

    private void TurnsHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_scrollToEnd || (_atEnd && _wasLive)) ScrollToEnd();
    }

    private void ScrollToEnd() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (TurnsHost.Children.Count == 0 || ConversationView.Visibility != Visibility.Visible) return;
        _scrollToEnd = false;
        _atEnd = true;
        ConversationView.UpdateLayout();
        ConversationView.ChangeView(null, ConversationView.ScrollableHeight, null, true);
    });

    private void UpdateWaitingLabel()
    {
        if (_waitingLabel is { } label) label.Text = MeetingChatWaitingStatus.Label(_phase, DateTimeOffset.Now - _phaseStartedAt, _phrases);
    }

    private void RenderTurn(MeetingChatCoordinator chat, MeetingChatTurn turn, TurnRow row, bool scopeChanged)
    {
        var live = turn.IsPending && turn.Id == chat.ActiveTurnId;
        var preview = live ? chat.AnswerPreview : "";
        var isLatest = turn.Id == chat.ActivityTurnId;
        var activities = isLatest ? chat.Activities : [];
        var runningTool = live && activities.LastOrDefault()?.State == MeetingChatActivityState.Running;
        var reasoning = isLatest ? string.Join("\n\n", chat.ReasoningSummaries.Where(item => item.Trim().Length > 0)) : "";
        var liveReasoning = live && !runningTool && preview.Length == 0 && chat.ReasoningIsStreaming && reasoning.Length > 0;
        var updates = (turn.Id == chat.ActiveTurnId ? chat.TurnControl?.Updates : turn.SteeringMessages) ?? [];
        var failed = turn.OriginalAnswer is null && !turn.IsPending;

        row.SetQuestion("scope", scopeChanged ? turn.ScopeLabel ?? "Meeting context changed" : null,
            () => Text(turn.ScopeLabel ?? "Meeting context changed", 12, Secondary));
        row.SetQuestion("question", $"{turn.Question}|{string.Join('|', updates)}|{turn.State == MeetingChatTurnState.SourceDeleted}", () => QuestionView(turn, updates));

        var title = activities.Count == 0 ? "" : live && preview.Length == 0 ? activities[^1].Title : $"{activities.Count} research step{(activities.Count == 1 ? "" : "s")}";
        row.Set("activity", activities.Count == 0 ? null : $"{runningTool}{title}" + string.Concat(activities.Select(item => $"|{item.Id}{item.State}{item.Output?.Length}{item.Error?.Length}")),
            () => Disclosure("activity:" + turn.Id, title, "\uE90F", () => ActivityRows(turn, activities), runningTool));
        row.Set("reasoning", reasoning.Length == 0 ? null : $"{liveReasoning}{reasoning}",
            () => Disclosure("reasoning:" + turn.Id, liveReasoning ? "Thinking…" : "Reasoning", "\uE82F", () => AnswerView(chat, reasoning, [], small: true), liveReasoning));

        if (live && !runningTool && !liveReasoning && preview.Length == 0)
        {
            TextBlock? label = null;
            row.Set("waiting", "waiting", () => label = Shimmer(Text("", 13, Secondary)));
            _waitingLabel = label ?? _liveLabel;
            _liveLabel = _waitingLabel;
        }
        else row.Set("waiting", null, () => null);

        // Citations are links only once the answer is saved and its sources were checked.
        var answer = turn.OriginalAnswer ?? (preview.Length > 0 ? preview : null);
        row.Set("answer", answer is null ? null : $"{turn.OriginalAnswer is not null}{answer}", () => AnswerView(chat, answer!, turn.OriginalAnswer is null ? [] : turn.Citations));
        row.Set("sources", turn.OriginalAnswer is not null && turn.Citations.Count > 0 ? $"{turn.Citations.Count}{chat.SourceMutationVersion}" : null,
            () => Disclosure("sources:" + turn.Id, MeetingChatSourceGroup.Label(turn.Citations), "\uE8A5", () => SourceRows(chat, turn)));
        row.AnswerActions.Set(turn.OriginalAnswer is null ? null : $"{ActualTheme}{turn.EditableDraft?.Length}", actions => AnswerActions(chat, turn, actions));
        row.Set("failure", failed ? $"{turn.State}{turn.Error}{Locked}{chat.CanRetry(turn)}" : null, () => FailureView(chat, turn));
    }

    private TextBlock? _liveLabel;

    private Grid QuestionView(MeetingChatTurn turn, IReadOnlyList<string> updates)
    {
        // The skill's name stands in for its "$id" tag.
        var words = turn.Question.Split((char[]?)null, 2, StringSplitOptions.None);
        var question = turn.SkillTitle is { } skill ? skill + (words.Length > 1 && words[1].Trim().Length > 0 ? " " + words[1].Trim() : "") : turn.Question;
        var body = new StackPanel { Spacing = 10 };
        if (turn.FileAttachments is { Count: > 0 } files)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var file in files) row.Children.Add(FilePreview(file, null));
            body.Children.Add(new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        }
        foreach (var text in updates.Prepend(question))
        {
            var block = Text(text, 14, Primary, selectable: true);
            block.LineHeight = 21;
            body.Children.Add(block);
        }
        var bubble = new Border { CornerRadius = new CornerRadius(16), Padding = new Thickness(14, 10, 14, 10), Background = Brush("MuesliBackgroundRaisedBrush"), Child = body };
        var copy = CopyButton(string.Join("\n\n", updates.Prepend(question)), "Copy message");
        bubble.MaxWidth = 560;
        bubble.HorizontalAlignment = HorizontalAlignment.Right;
        var actions = new HoverActions(bubble, HorizontalAlignment.Right);
        actions.Set("copy", _ => copy);
        return actions.Host;
    }

    private StackPanel FailureView(MeetingChatCoordinator chat, MeetingChatTurn turn)
    {
        var deleted = turn.State == MeetingChatTurnState.SourceDeleted;
        var message = turn.Error ?? (deleted ? "Answer removed because a source meeting was deleted"
            : turn.State == MeetingChatTurnState.Stopped ? "Request stopped" : "Request interrupted");
        var panel = new StackPanel { Spacing = 8 };
        var row = Columns("auto", "*");
        row.ColumnSpacing = 6;
        Place(row, 0, Icon(deleted ? "\uE8A5" : "\uE783", 13, Secondary));
        Place(row, 1, Text(message, 13, Secondary, selectable: true));
        panel.Children.Add(row);
        if (!chat.CanRetry(turn)) return panel;
        var retry = PlainButton(IconText("\uE72C", "Try again"));
        SetName(retry, "Try again");
        retry.Margin = new Thickness(-8, 0, 0, 0);
        retry.IsEnabled = !Locked;
        retry.Click += async (_, _) => { _scrollToEnd = true; await chat.RetryAsync(turn.Id); };
        panel.Children.Add(retry);
        return panel;
    }

    /// <summary>macOS AITool: one card per step, which opens to show what was asked and what came back.</summary>
    private StackPanel ActivityRows(MeetingChatTurn turn, IReadOnlyList<MeetingChatActivity> activities)
    {
        var rows = new StackPanel { Spacing = 10 };
        foreach (var activity in activities)
        {
            var (glyph, state, color) = activity.State switch
            {
                MeetingChatActivityState.Running => ("\uE823", "Running", Brush("MuesliAccentTextBrush")),
                MeetingChatActivityState.Completed => ("\uE930", "Completed", Secondary),
                MeetingChatActivityState.Failed => ("\uEA39", "Failed", Brush("MuesliErrorBrush")),
                _ => ("\uEA39", "Cancelled", Secondary)
            };
            var header = Columns("auto", "*", "auto", "auto", "auto");
            header.ColumnSpacing = 6;
            var title = Text(activity.Title, 12, Primary, maxLines: 1);
            title.FontWeight = FontWeights.Medium;
            var chevron = Icon("", 9, Secondary);
            Place(header, 0, Icon("\uE90F", 13, Secondary));
            Place(header, 1, title);
            Place(header, 2, Icon(glyph, 13, color));
            Place(header, 3, Text(state, 11, Secondary));
            Place(header, 4, chevron);
            var card = Disclosure($"tool:{turn.Id}:{activity.Id}", $"{activity.Title}, {state}", PlainButton(header, stretch: true), chevron, () =>
            {
                var sections = new StackPanel { Spacing = 12, Margin = new Thickness(8, 0, 8, 4) };
                foreach (var (label, content) in new[] { ("Input", activity.Detail), ("Output", activity.Output), ("Error", activity.Error) })
                {
                    if (string.IsNullOrWhiteSpace(content)) continue;
                    var name = Text(label, 11, Secondary);
                    name.FontWeight = FontWeights.SemiBold;
                    var text = Text(content, 12, Primary, selectable: true);
                    text.FontFamily = MonoFont;
                    sections.Children.Add(new StackPanel { Spacing = 4, Children = { name, text } });
                }
                return sections;
            });
            rows.Children.Add(new Border
            {
                Padding = new Thickness(4, 6, 4, 6), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                BorderBrush = Brush("MuesliBorderBrush"), Background = Brush("MuesliBackgroundRaisedBrush"), Child = card
            });
        }
        return rows;
    }

    /// <summary>macOS AIDisclosure: a quiet row that opens in place and stays open when it is redrawn. Its title
    /// shimmers while the work it names is running.</summary>
    private StackPanel Disclosure(string key, string title, string glyph, Func<UIElement> content, bool active = false)
    {
        var chevron = Icon("", 9, Secondary);
        var header = IconText(glyph, title);
        if (active) Shimmer((TextBlock)header.Children[1]);
        header.Children.Add(chevron);
        var button = PlainButton(header);
        button.Margin = new Thickness(-8, 0, 0, 0);
        return Disclosure(key, title, button, chevron, content);
    }

    private StackPanel Disclosure(string key, string name, Button button, FontIcon chevron, Func<UIElement> content)
    {
        var body = new Border { Padding = new Thickness(0, 8, 0, 4), Visibility = Visibility.Collapsed };
        void Update()
        {
            var open = _openDisclosures.Contains(key);
            chevron.Glyph = open ? "\uE70E" : "\uE70D";
            if (open) body.Child ??= content();
            body.Visibility = Show(open);
            SetName(button, $"{name}, {(open ? "expanded" : "collapsed")}");
        }
        var panel = new StackPanel();
        button.Click += (_, _) =>
        {
            var opened = !_openDisclosures.Remove(key);
            if (opened) _openDisclosures.Add(key);
            Update();
            if (opened) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => panel.StartBringIntoView());
        };
        Update();
        panel.Children.Add(button);
        panel.Children.Add(body);
        return panel;
    }

    // ── Answers ─────────────────────────────────────────────────────────────────────────────────

    private static FontFamily MonoFont => (FontFamily)Application.Current.Resources["MuesliMonoFontFamily"];

    /// <summary>Draws an answer's Markdown. Only checked citations are links; nothing the model writes is.</summary>
    private StackPanel AnswerView(MeetingChatCoordinator chat, string answer, IReadOnlyList<MeetingChatCitation> citations, bool small = false)
    {
        var panel = new StackPanel { Spacing = small ? 6 : 10 };
        RichTextBlock? text = null;
        // A blank line before a table, a rule or code would add to the space already there.
        void EndText()
        {
            while (text is { Blocks.Count: > 1 } && text.Blocks[^1] is Paragraph { Inlines: [Run { Text: "" }] or { Count: 0 } }) text.Blocks.RemoveAt(text.Blocks.Count - 1);
            text = null;
        }
        foreach (var block in ChatMarkdown.Parse(MeetingChatClient.DisplayText(answer)))
        {
            switch (block)
            {
                case ChatMarkdownBlock.Code code:
                    EndText();
                    panel.Children.Add(CodeView(code.Text));
                    break;
                case ChatMarkdownBlock.Table table:
                    EndText();
                    panel.Children.Add(TableView(chat, table, citations));
                    break;
                case ChatMarkdownBlock.Quote quote:
                    EndText();
                    panel.Children.Add(QuoteView(chat, quote.Text, citations, small));
                    break;
                case ChatMarkdownBlock.Line line when line.Text.Trim() is "---" or "***" or "___":
                    EndText();
                    panel.Children.Add(new Border { Height = 1, Background = Brush("MuesliBorderBrush") });
                    break;
                case ChatMarkdownBlock.Line line when line.Text.Trim().Length > 0 || text is not null:
                    if (text is null)
                    {
                        text = RichText(small);
                        panel.Children.Add(text);
                    }
                    text.Blocks.Add(Paragraph(chat, line.Text, citations, text, small));
                    break;
            }
        }
        return panel;
    }

    private Grid QuoteView(MeetingChatCoordinator chat, string quote, IReadOnlyList<MeetingChatCitation> citations, bool small)
    {
        var text = RichText(small);
        text.Foreground = Secondary;
        foreach (var line in quote.Split('\n')) text.Blocks.Add(Paragraph(chat, line, citations, text, small));
        var view = Columns("auto", "*");
        Place(view, 0, new Border { Width = 3, CornerRadius = new CornerRadius(2), Background = Brush("MuesliBorderBrush") });
        Place(view, 1, text);
        return view;
    }

    private RichTextBlock RichText(bool small) => new()
    {
        // Unlike TextBlock, it does not take the app's font from the theme.
        FontFamily = (FontFamily)Application.Current.Resources["MuesliFontFamily"], FontSize = small ? 12 : 15, LineHeight = small ? 18 : 23, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = small ? Secondary : Primary
    };

    private Paragraph Paragraph(MeetingChatCoordinator chat, string source, IReadOnlyList<MeetingChatCitation> citations, FrameworkElement anchor, bool small, bool bold = false)
    {
        // Placeholders survive the inline parser, which would read [[S1]] as text and links as links.
        source = MeetingChatClient.ReplaceMarkers(source, key => MeetingChatExport.CitationIndex(citations, key) is { } index ? $"[{index + 1}](citation:{index})" : null);
        var (line, indent, marker) = ChatMarkdown.ParseLine(source);
        var markerWidth = marker.Length switch { 0 => 0, 1 => BulletWidth, _ => NumberWidth };
        var paragraph = new Paragraph
        {
            Margin = new Thickness(indent * ListIndent + markerWidth, line.Heading > 0 ? 8 : 0, 0, line.Heading > 0 ? 6 : 2), TextIndent = -markerWidth
        };
        if (line.Heading == 1 && !small)
        {
            paragraph.FontSize = 18;
            paragraph.LineHeight = 26;
        }
        else if (string.IsNullOrWhiteSpace(source))
        {
            paragraph.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            paragraph.LineHeight = BlankLineHeight;
        }
        if (marker.Length > 0) paragraph.Inlines.Add(new InlineUIContainer { Child = ListMarker(marker, markerWidth, small) });
        foreach (var run in line.Runs)
        {
            var citation = run.Link is { } link && link.StartsWith("citation:", StringComparison.Ordinal) && int.TryParse(link["citation:".Length..], out var number)
                && number < citations.Count ? citations[number] : null;
            var text = new Run
            {
                Text = citation is null ? run.Text : $"[{run.Text}]",
                FontWeight = bold || run.Bold || line.Heading > 0 ? FontWeights.SemiBold : FontWeights.Normal,
                FontStyle = run.Italic ? global::Windows.UI.Text.FontStyle.Italic : global::Windows.UI.Text.FontStyle.Normal
            };
            if (run.Code) { text.FontFamily = MonoFont; text.FontSize = small ? 11 : 13; }
            if (citation is null) { paragraph.Inlines.Add(text); continue; }
            var hyperlink = new Hyperlink { UnderlineStyle = UnderlineStyle.None, Foreground = Brush("MuesliAccentTextBrush") };
            hyperlink.Inlines.Add(text);
            SetName(hyperlink, $"Source {run.Text}: {citation.Title}, {citation.Kind.Label()}");
            ToolTipService.SetToolTip(hyperlink, $"{citation.Title} · {citation.Kind.Label()}");
            hyperlink.Click += (_, _) => ShowCitation(chat, citation, anchor);
            paragraph.Inlines.Add(hyperlink);
        }
        return paragraph;
    }

    private const double BlankLineHeight = 10;
    private const double ListIndent = 16;
    private const double BulletWidth = 22;
    private const double NumberWidth = 30;
    private const double MarkerGap = 8;

    private TextBlock ListMarker(string marker, double width, bool small) => new()
    {
        Text = marker, FontSize = small ? 12 : 15, Foreground = Secondary, TextAlignment = TextAlignment.Right, IsColorFontEnabled = false,
        Width = width - MarkerGap, Margin = new Thickness(0, 0, MarkerGap, 0)
    };

    private Border CodeView(string code)
    {
        var text = Text(code, 13, Primary, selectable: true);
        text.TextWrapping = TextWrapping.NoWrap;
        text.FontFamily = MonoFont;
        text.Margin = new Thickness(12, 10, 12, 12);
        var panel = new Grid();
        panel.Children.Add(new ScrollViewer { Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var copy = CopyButton(code, "Copy code");
        // Long lines scroll underneath it.
        panel.Children.Add(new Border { Background = Brush("MuesliBackgroundDeepBrush"), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Child = copy });
        return new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Brush("MuesliBorderBrush"), Background = Brush("MuesliBackgroundDeepBrush"), Child = panel };
    }

    private Border TableView(MeetingChatCoordinator chat, ChatMarkdownBlock.Table table, IReadOnlyList<MeetingChatCitation> citations)
    {
        var grid = new Grid();
        for (var column = 0; column < table.Rows[0].Count; column++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MaxWidth = 320 });
        for (var row = 0; row < table.Rows.Count; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < table.Rows[row].Count; column++)
            {
                var text = RichText(small: false);
                (text.FontSize, text.LineHeight) = (13, 19);
                text.Blocks.Add(Paragraph(chat, table.Rows[row][column], citations, text, small: true, bold: row == 0));
                var cell = new Border { Child = text, Padding = new Thickness(10, 6, 14, 6), BorderBrush = Brush("MuesliBorderBrush"), BorderThickness = new Thickness(0, row == 0 ? 0 : 1, 0, 0) };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new Border
        {
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Brush("MuesliBorderBrush"), HorizontalAlignment = HorizontalAlignment.Left,
            Child = new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }
        };
    }

    /// <summary>macOS MeetingChatSourcesView: passages grouped by meeting, keeping the answer's numbers.</summary>
    private StackPanel SourceRows(MeetingChatCoordinator chat, MeetingChatTurn turn)
    {
        var groups = new StackPanel { Spacing = 12 };
        foreach (var group in MeetingChatSourceGroup.Grouped(turn.Citations))
        {
            var panel = new StackPanel { Spacing = 4 };
            var header = Columns("auto", "*", "auto");
            Place(header, 0, Icon("\uE8A5", 13, Secondary));
            Place(header, 1, Text(group.Title, 14, Primary, maxLines: 2));
            Place(header, 2, Text(DateAndTime(group.StartDate), 11, Secondary));
            panel.Children.Add(header);
            foreach (var passage in group.Passages)
            {
                var content = new StackPanel { Spacing = 2 };
                content.Children.Add(Text($"[{passage.Number}] {passage.Metadata}", 11, Secondary));
                content.Children.Add(Text(passage.Preview, 13, Primary, maxLines: 2));
                var button = PlainButton(content, stretch: true);
                SetName(button, $"Passage {passage.Number}, {passage.Metadata}: {passage.Preview}");
                button.Click += (_, _) => ShowCitation(chat, passage.Citation, button);
                panel.Children.Add(button);
            }
            groups.Children.Add(panel);
        }
        return groups;
    }

    /// <summary>macOS MeetingChatCitationView: the cited passage, whether it is still current, and a way to it.</summary>
    private async void ShowCitation(MeetingChatCoordinator chat, MeetingChatCitation citation, FrameworkElement anchor)
    {
        var panel = new StackPanel { Spacing = 12, Width = 400 };
        panel.Children.Add(IconText("\uE8A5", citation.Kind.Label()));
        var title = Text(citation.Title, 18, Primary, maxLines: 3);
        title.FontWeight = FontWeights.SemiBold;
        panel.Children.Add(title);
        panel.Children.Add(Text($"{DateAndTime(citation.StartDate)} · {citation.Kind.Label()}{(citation.Timestamp is { } time ? " · " + time : "")}", 12, Secondary));
        var excerpt = Text(citation.Excerpt, 14, Primary, selectable: true);
        excerpt.FontSize = 15;
        excerpt.LineHeight = 23;
        excerpt.Margin = new Thickness(14);
        panel.Children.Add(new Border { CornerRadius = new CornerRadius(10), Background = Brush("MuesliBackgroundDeepBrush"), Child = new ScrollViewer { MaxHeight = 280, Content = excerpt } });
        var status = Text("", 12, Brush("MuesliWarningTextBrush"));
        status.Visibility = Visibility.Collapsed;
        panel.Children.Add(status);
        var openLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new FontIcon { Glyph = "\uE8A7", FontSize = 12 }, new TextBlock { Text = "Open in meeting" } } };
        var open = new Button { Content = openLabel, Style = (Style)Application.Current.Resources["MuesliPrimaryButtonStyle"], IsEnabled = false };
        panel.Children.Add(open);
        var flyout = new Flyout { Content = panel };
        flyout.Opened += Overlay_Opened;
        flyout.Closed += Overlay_Closed;
        open.Click += (_, _) =>
        {
            flyout.Hide();
            if (chat.SelectedSessionId is { } sessionId) Shell?.OpenMeetingAt(new MeetingChatDocumentTarget(citation, sessionId));
        };
        flyout.ShowAt(anchor);
        var source = await chat.SourceAsync(citation.MeetingId);
        open.IsEnabled = source is not null;
        if (source is not null && source.Revision == citation.Revision) return;
        status.Text = source is null ? "This source is no longer available." : "This source changed since the answer was written.";
        status.Visibility = Visibility.Visible;
    }

    private StackPanel? AnswerActions(MeetingChatCoordinator chat, MeetingChatTurn turn, HoverActions actions)
    {
        if (chat.Sessions.FirstOrDefault(item => item.Id == turn.SessionId) is not { } session) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(-8, 0, 0, 0) };
        row.Children.Add(CopyButton(MeetingChatExport.ClipboardText(turn), "Copy answer"));
        var menu = new MenuFlyout();
        actions.KeepVisibleWhileOpen(menu);
        void Add(string text, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += async (_, _) => await run();
            menu.Items.Add(item);
        }
        Add("Export answer…", () => ExportAsync(turn, session, false));
        if (turn.EditableDraft is not null)
        {
            Add("Copy edited draft", () => App.Clipboard.SetTextAsync(MeetingChatExport.ClipboardText(turn, useEditedDraft: true)));
            Add("Export edited draft…", () => ExportAsync(turn, session, true));
        }
        var export = PlainButton(IconText("\uE896", "Export"));
        SetName(export, "Export");
        export.Flyout = menu;
        row.Children.Add(export);
        if (turn.EditableDraft is not null)
        {
            var saved = Icon("\uE73E", 12, Secondary);
            SetName(saved, "Edited draft saved", tooltip: true);
            row.Children.Add(saved);
        }
        return row;
    }

    private Button CopyButton(string text, string name)
    {
        var icon = Icon("\uE8C8", 12, Secondary);
        var label = Text("Copy", 12, Secondary);
        // Wide enough for either word, so nothing beside it moves.
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, MinWidth = 64 };
        content.Children.Add(icon);
        content.Children.Add(label);
        var button = PlainButton(content);
        SetName(button, name);
        button.Click += async (_, _) =>
        {
            try { await App.Clipboard.SetTextAsync(text); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { label.Text = "Try again"; return; }
            label.Text = "Copied";
            SwapGlyph(icon, "\uE73E");
            await Task.Delay(2000);
            label.Text = "Copy";
            SwapGlyph(icon, "\uE8C8");
        };
        return button;
    }

    /// <summary>Saves the answer as Markdown or PDF with the meeting export writer, then opens it.</summary>
    private static async Task ExportAsync(MeetingChatTurn turn, MeetingChatSession session, bool useEditedDraft)
    {
        var markdown = MeetingChatExport.Markdown(turn, session, useEditedDraft);
        if (await App.FilePickers.PickSaveFileAsync(new FilePickerRequest("Export answer", MeetingDocumentWriter.ExportExtensions, "Chat answer.md")) is not { } picked) return;
        try
        {
            await Task.Run(() => MeetingDocumentWriter.Write(markdown, picked.Path));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(picked.Path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            await App.Dialogs.ShowWarningAsync(error.Message, "Export failed");
        }
    }
}
