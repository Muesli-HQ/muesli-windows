using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Windows.UI.ViewManagement;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatView
{
    private const double EndTolerance = 24;
    private const double WaitingFade = 0.45;
    private static readonly TimeSpan CopiedNotice = TimeSpan.FromSeconds(2);

    private sealed class TurnCard(StackPanel root)
    {
        public StackPanel Root { get; } = root;
        public string Signature { get; set; } = "";
        public MeetingChatAnswerView? Preview { get; set; }
        public MeetingChatAnswerView? Reasoning { get; set; }
        public TextBlock? ReasoningTitle { get; set; }
        public (TextBlock Label, string Phase)? Waiting { get; set; }
    }

    private readonly DispatcherTimer _waitingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<Guid, TurnCard> _cards = [];
    private readonly HashSet<string> _openDisclosures = [];
    private readonly Dictionary<Guid, double> _scrollOffsets = [];
    private IReadOnlyList<string> _phrases = MeetingChatWaitingStatus.Phrases;
    private DateTimeOffset _phaseStartedAt = DateTimeOffset.Now;
    private string _phase = "";
    private string _turnOrder = "";
    private Guid? _renderedSession;
    private bool _followsAnswer = true;

    private void RenderTurns(MeetingChatCoordinator chat)
    {
        if (chat.Phase != _phase)
        {
            _phase = chat.Phase;
            _phaseStartedAt = DateTimeOffset.Now;
            _phrases = MeetingChatWaitingStatus.Phrases.OrderBy(_ => Random.Shared.Next()).ToList();
        }
        var isNewSession = _renderedSession != chat.SelectedSessionId;
        _renderedSession = chat.SelectedSessionId;
        var order = chat.SelectedSessionId + "|" + string.Join('|', chat.Turns.Select(turn => turn.Id)) + "|" + chat.Scope;
        if (order != _turnOrder)
        {
            _turnOrder = order;
            ArrangeTurns(chat);
        }
        foreach (var turn in chat.Turns) UpdateTurn(chat, turn, _cards[turn.Id]);

        if (_cards.Values.Any(card => card.Waiting is not null)) { UpdateWaitingLabels(); _waitingTimer.Start(); }
        else _waitingTimer.Stop();
        if (isNewSession) RestoreScroll();
    }

    private void ArrangeTurns(MeetingChatCoordinator chat)
    {
        TurnsHost.Children.Clear();
        var kept = chat.Turns.Select(turn => turn.Id).ToHashSet();
        foreach (var id in _cards.Keys.Where(id => !kept.Contains(id)).ToList()) _cards.Remove(id);
        for (var index = 0; index < chat.Turns.Count; index++)
        {
            var turn = chat.Turns[index];
            if (!turn.Scope.Equals(index == 0 ? chat.Scope : chat.Turns[index - 1].Scope))
                TurnsHost.Children.Add(new TextBlock { Text = turn.ScopeLabel ?? "Meeting context changed", Style = (Style)Application.Current.Resources["MuesliCaptionStyle"] });
            if (!_cards.TryGetValue(turn.Id, out var card)) _cards[turn.Id] = card = new TurnCard(new StackPanel { Spacing = 20 });
            TurnsHost.Children.Add(card.Root);
        }
    }

    private void UpdateTurn(MeetingChatCoordinator chat, MeetingChatTurn turn, TurnCard card)
    {
        var isLive = turn.IsPending && turn.Id == chat.ActiveTurnId;
        var hasActivity = turn.Id == chat.ActivityTurnId;
        var preview = isLive ? chat.AnswerPreview : "";
        var reasoning = hasActivity ? string.Join("\n\n", chat.ReasoningSummaries.Where(summary => summary.Trim().Length > 0)) : "";
        var activities = hasActivity ? chat.Activities : [];
        var isResearching = isLive && activities is [.., { State: MeetingChatActivityState.Running }];
        var isThinking = isLive && !isResearching && preview.Length == 0 && chat.ReasoningIsStreaming && reasoning.Length > 0;
        var phase = !turn.IsPending || isResearching || isThinking || preview.Length > 0 ? ""
            : isLive && chat.Phase.Length > 0 ? chat.Phase
            : turn.State == MeetingChatTurnState.Finding ? "Finding meeting context" : "Preparing answer";
        var signature = string.Join('|', turn.State, turn.OriginalAnswer?.Length, turn.EditableDraft?.Length, turn.Citations.Count, turn.Error, Locked,
            preview.Length > 0, reasoning.Length > 0, phase, string.Join(',', activities.Select(item => $"{item.State}{item.Output?.Length}{item.Error?.Length}")));
        if (signature != card.Signature)
        {
            card.Signature = signature;
            BuildTurn(chat, turn, card, activities, isLive && preview.Length == 0, phase, hasReasoning: reasoning.Length > 0, hasPreview: preview.Length > 0);
        }
        card.Preview?.Show(preview, []);
        card.Reasoning?.Show(reasoning, []);
        if (card.ReasoningTitle is { } title) title.Text = isThinking ? "Thinking\u2026" : "Reasoning";
    }

    private void BuildTurn(MeetingChatCoordinator chat, MeetingChatTurn turn, TurnCard card, IReadOnlyList<MeetingChatActivity> activities,
        bool namesLatestActivity, string phase, bool hasReasoning, bool hasPreview)
    {
        card.Preview = card.Reasoning = null;
        card.ReasoningTitle = null;
        card.Waiting = null;
        card.Root.Children.Clear();
        var question = new Border { Style = Named("ChatQuestionStyle"), Child = new TextBlock { Text = turn.Question, Style = Named("ChatQuestionTextStyle") } };
        card.Root.Children.Add(WithActions(question, CopyButton("Copy question", () => turn.Question), HorizontalAlignment.Right));

        var answer = new StackPanel { Spacing = 14 };
        if (activities.Count > 0)
        {
            var label = namesLatestActivity ? activities[^1].Title : MeetingChatFormat.Count(activities.Count, "research step");
            answer.Children.Add(Disclosure($"activity:{turn.Id}", label, "\uE90F", ActivityRows(activities), out _));
        }
        if (hasReasoning)
        {
            card.Reasoning = new MeetingChatAnswerView { IsSecondary = true };
            answer.Children.Add(Disclosure($"reasoning:{turn.Id}", "Reasoning", "\uEA80", card.Reasoning, out var title));
            card.ReasoningTitle = title;
        }
        if (phase.Length > 0)
        {
            var label = new TextBlock { Style = Named("ChatSecondaryTextStyle") };
            AutomationProperties.SetLiveSetting(label, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            Shimmer(label);
            card.Waiting = (label, phase);
            answer.Children.Add(label);
        }
        if (hasPreview) answer.Children.Add(card.Preview = new MeetingChatAnswerView());

        if (turn.OriginalAnswer is { } text)
        {
            var view = new MeetingChatAnswerView();
            view.CitationInvoked += (citation, anchor) => ShowCitation(chat, citation, anchor);
            view.Show(text, turn.Citations);
            answer.Children.Add(view);
            if (turn.Citations.Count > 0) answer.Children.Add(Disclosure($"sources:{turn.Id}", MeetingChatSourceGroup.Label(turn.Citations), "\uE736", SourceRows(chat, turn), out _));
            card.Root.Children.Add(AnswerActions(chat, turn) is { } actions ? WithActions(answer, actions, HorizontalAlignment.Left) : answer);
            return;
        }
        if (turn.State == MeetingChatTurnState.SourceDeleted)
            answer.Children.Add(IconLine("\uE74D", "Answer removed because one of its sources was deleted", "ChatSecondaryTextStyle"));
        else if (!turn.IsPending)
        {
            answer.Children.Add(IconLine("\uE7BA", turn.Error ?? (turn.State == MeetingChatTurnState.Stopped ? "Request stopped" : "Request interrupted"), "ChatSecondaryTextStyle"));
            var retry = new Button { Content = IconLine("\uE72C", "Try again"), Style = Named("ChatButtonStyle"), Margin = new Thickness(-8, 0, 0, 0), IsEnabled = !Locked };
            AutomationProperties.SetAutomationId(retry, "meeting-chat-retry");
            retry.Click += async (_, _) =>
            {
                CheckProvider();
                if (_provider.IsReady) await chat.RetryAsync(turn.Id);
                else RenderComposer(chat);
            };
            answer.Children.Add(retry);
        }
        card.Root.Children.Add(answer);
    }

    private void RememberScroll()
    {
        if (_renderedSession is not { } id) return;
        _followsAnswer = ConversationView.VerticalOffset >= ConversationView.ScrollableHeight - EndTolerance;
        if (_followsAnswer) _scrollOffsets.Remove(id);
        else _scrollOffsets[id] = ConversationView.VerticalOffset;
    }

    private void RestoreScroll()
    {
        if (_renderedSession is not { } id) return;
        if (!_scrollOffsets.TryGetValue(id, out var offset)) { _followsAnswer = true; FollowAnswer(); return; }
        _followsAnswer = false;
        ConversationView.UpdateLayout();
        ConversationView.ChangeView(null, offset, null, true);
    }

    private void FollowAnswer()
    {
        if (!_followsAnswer) return;
        ConversationView.UpdateLayout();
        ConversationView.ChangeView(null, ConversationView.ScrollableHeight, null, true);
    }

    private void UpdateWaitingLabels()
    {
        foreach (var card in _cards.Values)
            if (card.Waiting is { } waiting)
                waiting.Label.Text = MeetingChatWaitingStatus.Label(waiting.Phase, DateTimeOffset.Now - _phaseStartedAt, _phrases);
    }

    private static void Shimmer(TextBlock label)
    {
        if (!new UISettings().AnimationsEnabled) return;
        var fade = new DoubleAnimation { From = 1, To = WaitingFade, Duration = TimeSpan.FromSeconds(0.9), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        Storyboard.SetTarget(fade, label);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard { Children = { fade } };
        label.Loaded += (_, _) => storyboard.Begin();
        label.Unloaded += (_, _) => storyboard.Stop();
    }

    private static StackPanel WithActions(FrameworkElement message, FrameworkElement actions, HorizontalAlignment alignment)
    {
        actions.HorizontalAlignment = alignment;
        actions.Opacity = 0;
        actions.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) };
        var group = new StackPanel { Spacing = 4, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { message, actions } };
        bool isOver = false, hasFocus = false;
        void Reveal() => actions.Opacity = isOver || hasFocus ? 1 : 0;
        group.PointerEntered += (_, _) => { isOver = true; Reveal(); };
        group.PointerExited += (_, _) => { isOver = false; Reveal(); };
        actions.GotFocus += (_, _) => { hasFocus = true; Reveal(); };
        actions.LostFocus += (_, _) => { hasFocus = false; Reveal(); };
        return group;
    }

    private StackPanel Disclosure(string key, string title, string glyph, UIElement content, out TextBlock label)
    {
        var header = IconLine(glyph, title);
        label = (TextBlock)header.Children[1];
        var body = new Border { Child = content, Margin = new Thickness(0, 8, 0, 0), Visibility = Shown(_openDisclosures.Contains(key)) };
        var toggle = new ToggleButton { Content = header, Style = Named("ChatDisclosureStyle"), IsChecked = _openDisclosures.Contains(key) };
        AutomationProperties.SetName(toggle, title);
        toggle.Checked += (_, _) => { _openDisclosures.Add(key); _followsAnswer = false; body.Visibility = Visibility.Visible; };
        toggle.Unchecked += (_, _) => { _openDisclosures.Remove(key); body.Visibility = Visibility.Collapsed; };
        return new StackPanel { Children = { toggle, body } };
    }

    private StackPanel ActivityRows(IReadOnlyList<MeetingChatActivity> activities)
    {
        var rows = new StackPanel { Spacing = 10 };
        foreach (var activity in activities)
        {
            var row = new StackPanel { Spacing = 3 };
            row.Children.Add(IconLine(activity.State switch
            {
                MeetingChatActivityState.Running => "\uE916",
                MeetingChatActivityState.Completed => "\uE73E",
                MeetingChatActivityState.Failed => "\uE7BA",
                _ => "\uE711"
            }, activity.Title, "ChatSecondaryTextStyle"));
            if (activity.Detail.Length > 0) row.Children.Add(Detail(activity.Detail, "MuesliCaptionStyle"));
            if (activity.Output is { Length: > 0 } output) row.Children.Add(Detail(output, "ChatMonoTextStyle"));
            if (activity.Error is { Length: > 0 } error) row.Children.Add(Detail(error, "ChatWarningTextStyle"));
            rows.Children.Add(row);
        }
        return rows;

        TextBlock Detail(string text, string style) => new()
        {
            Text = text, MaxLines = 6, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(19, 0, 0, 0),
            Style = Resources.TryGetValue(style, out var own) ? (Style)own : (Style)Application.Current.Resources[style]
        };
    }

    private StackPanel SourceRows(MeetingChatCoordinator chat, MeetingChatTurn turn)
    {
        var groups = new StackPanel { Spacing = 12 };
        foreach (var group in MeetingChatSourceGroup.Grouped(turn.Citations))
        {
            var isDictation = group.Passages[0].Citation.IsDictation;
            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new FontIcon { Glyph = isDictation ? "\uE720" : "\uE8A5", Style = Named("ChatIconStyle") });
            AddTo(header, 1, new TextBlock { Text = group.Title, Style = Named("ChatStrongTextStyle"), MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            AddTo(header, 2, new TextBlock { Text = MeetingChatFormat.AbbreviatedDate(group.StartDate), Style = (Style)Application.Current.Resources["MuesliMetadataStyle"], VerticalAlignment = VerticalAlignment.Center });
            var panel = new StackPanel { Spacing = 4, Children = { header } };
            foreach (var passage in group.Passages) panel.Children.Add(PassageButton(chat, group, passage));
            groups.Children.Add(panel);
        }
        return groups;
    }

    private Button PassageButton(MeetingChatCoordinator chat, MeetingChatSourceGroup group, MeetingChatSourceGroup.Passage passage)
    {
        var content = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = $"[{passage.Number}] {passage.Metadata}", Style = (Style)Application.Current.Resources["MuesliCaptionStyle"] },
                new TextBlock { Text = passage.Preview, Style = Named("ChatTextStyle"), MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        var button = new Button { Content = content, Style = Named("ChatRowButtonStyle") };
        ToolTipService.SetToolTip(button, $"Read passage {passage.Number} from {group.Title}");
        AutomationProperties.SetName(button, $"Passage {passage.Number}, {passage.Citation.Kind.Label()}{(passage.Citation.Timestamp is { } time ? ", " + time : "")}: {passage.Preview}");
        AutomationProperties.SetAutomationId(button, "meeting-chat-passage-" + passage.Citation.SourceKey);
        button.Click += (_, _) => ShowCitation(chat, passage.Citation, button);
        return button;
    }

    private static void AddTo(Grid grid, int column, FrameworkElement element)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private async void ShowCitation(MeetingChatCoordinator chat, MeetingChatCitation citation, FrameworkElement anchor)
    {
        var app = Application.Current.Resources;
        var status = new TextBlock { Style = Named("ChatWarningTextStyle"), Visibility = Visibility.Collapsed };
        var open = new Button { Content = citation.IsDictation ? "Open dictation" : "Open in meeting", Style = (Style)app["MuesliPrimaryButtonStyle"], IsEnabled = false };
        AutomationProperties.SetAutomationId(open, "meeting-chat-open-source");
        var panel = new StackPanel
        {
            Spacing = 12, Width = 400,
            Children =
            {
                IconLine(citation.IsDictation ? "\uE720" : "\uE8A5", citation.Kind.Label(), "ChatSecondaryTextStyle"),
                new TextBlock { Text = citation.Title, Style = (Style)app["MuesliTitle3Style"], TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = MeetingChatFormat.AbbreviatedDateTime(citation.StartDate) + (citation.Timestamp is { } time ? $" \u00B7 {time}" : ""), Style = (Style)app["MuesliCaptionStyle"] },
                new Border { Style = Named("ChatPassageBoxStyle"), Child = new ScrollViewer { MaxHeight = 300, Content = new TextBlock { Text = citation.Excerpt, Style = Named("ChatPassageTextStyle") } } },
                status, open
            }
        };
        var flyout = new Flyout { Content = panel };
        open.Click += (_, _) =>
        {
            flyout.Hide();
            OpenSource(chat, citation);
        };
        flyout.ShowAt(anchor);
        var source = await chat.SourceAsync(citation);
        open.IsEnabled = source is not null;
        status.Text = source is null ? "This source is no longer available." : "This source changed since the answer was written.";
        status.Visibility = Shown(source is null || source.Revision != citation.Revision);
    }

    private void OpenSource(MeetingChatCoordinator chat, MeetingChatCitation citation)
    {
        if (chat.SelectedSessionId is not { } sessionId) return;
        if (!citation.IsDictation)
        {
            if (App.Library.FindMeeting(citation.MeetingId) is null) { chat.ErrorMessage = "This source meeting is no longer available."; return; }
            Shell?.ShowMeetingDocument(citation.MeetingId, new MeetingChatDocumentTarget(citation, sessionId));
            return;
        }
        Ancestor<Frame>(this)?.Navigate(typeof(Pages.DictationsPage), citation.MeetingId);
        Shell?.SyncRailSelection("dictations");
    }

    private Button CopyButton(string label, Func<string> text)
    {
        var content = IconLine("\uE8C8", "Copy");
        var button = new Button { Content = content, Style = Named("ChatCaptionButtonStyle") };
        ToolTipService.SetToolTip(button, label);
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        {
            await App.Clipboard.SetTextAsync(text());
            Show("\uE73E", "Copied");
            await Task.Delay(CopiedNotice);
            Show("\uE8C8", "Copy");
        };
        return button;

        void Show(string glyph, string caption)
        {
            ((FontIcon)content.Children[0]).Glyph = glyph;
            ((TextBlock)content.Children[1]).Text = caption;
        }
    }

    private StackPanel? AnswerActions(MeetingChatCoordinator chat, MeetingChatTurn turn)
    {
        if (chat.Sessions.FirstOrDefault(item => item.Id == turn.SessionId) is not { } session) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(-6, 0, 0, 0) };
        row.Children.Add(CopyButton("Copy answer", () => MeetingChatExport.ClipboardText(turn)));
        var export = new Button { Content = IconLine("\uE74E", "Export"), Style = Named("ChatCaptionButtonStyle") };
        AutomationProperties.SetName(export, "Export answer");
        export.Click += async (_, _) => await ExportAsync(turn, session, false);
        row.Children.Add(export);
        if (turn.EditableDraft is null) return row;

        var menu = new MenuFlyout();
        AddItem("Export answer\u2026", () => ExportAsync(turn, session, false));
        AddItem("Copy edited draft", () => App.Clipboard.SetTextAsync(MeetingChatExport.ClipboardText(turn, useEditedDraft: true)));
        AddItem("Export edited draft\u2026", () => ExportAsync(turn, session, true));
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 12 }, Style = Named("ChatCaptionButtonStyle"), Flyout = menu };
        AutomationProperties.SetName(more, "Edited draft saved. More actions");
        ToolTipService.SetToolTip(more, "Edited draft saved");
        row.Children.Add(more);
        return row;

        void AddItem(string text, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += async (_, _) => await run();
            menu.Items.Add(item);
        }
    }

    private static async Task ExportAsync(MeetingChatTurn turn, MeetingChatSession session, bool useEditedDraft)
    {
        var markdown = MeetingChatExport.Markdown(turn, session, useEditedDraft);
        if (await App.FilePickers.PickSaveFileAsync(new FilePickerRequest("Export answer", MeetingDocumentWriter.ApprovedExportExtensions, "Meeting answer.md")) is not { } picked) return;
        try
        {
            await Task.Run(() => MeetingDocumentWriter.Write(markdown, picked.Path));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(picked.Path) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            await App.Dialogs.ShowWarningAsync(error.Message, "Export failed");
        }
    }

    private StackPanel IconLine(string glyph, string text, string? style = null)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (style is not null)
        {
            icon.Style = Named("ChatIconStyle");
            label.Style = Named(style);
        }
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, label } };
    }
}
