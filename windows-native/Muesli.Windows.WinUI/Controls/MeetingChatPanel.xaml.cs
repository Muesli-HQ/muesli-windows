using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>
/// The conversation on the Chat page: the answers, the meetings this chat reads, a composer, and
/// a line that says which provider receives the meeting text. Turns are drawn in code because an answer is rich text with
/// citation links, which a data template cannot build.
/// </summary>
public sealed partial class MeetingChatPanel : UserControl
{
    public MeetingChatViewModel ViewModel { get; } = new(App.Library, App.Settings, App.UiDispatcher);

    public MeetingChatPanel()
    {
        InitializeComponent();
        ViewModel.TurnsChanged += (_, _) => RenderTurns();
        ViewModel.ContextChanged += (_, _) => RenderContext();
        Unloaded += (_, _) => ViewModel.Dispose();
    }

    public void Load(ChatPageRequest? request) => ViewModel.Load(request);

    /// <summary>Returns to the chat that was open when the page was last left.</summary>
    public void Restore() => ViewModel.Restore();

    public void FocusQuestion() => QuestionBox.Focus(FocusState.Programmatic);

    public Visibility Invert(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void RenderTurns()
    {
        TurnsHost.Children.Clear();
        foreach (var turn in ViewModel.Turns) TurnsHost.Children.Add(TurnView(turn));
        RenderIndex();
        // Keep the newest question and its answer in view.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            ConversationScroll.UpdateLayout();
            ConversationScroll.ChangeView(null, ConversationScroll.ScrollableHeight, null, true);
        });
    }

    /// <summary>
    /// With no chat open the pane lists the recent chats; opening one replaces the list with that
    /// conversation. The two never show together.
    /// </summary>
    private void RenderIndex()
    {
        var index = ViewModel.CurrentChatId is null;
        IndexScroll.Visibility = index ? Visibility.Visible : Visibility.Collapsed;
        ConversationScroll.Visibility = index ? Visibility.Collapsed : Visibility.Visible;
        IndexRows.Children.Clear();
        if (!index) return;

        foreach (var chat in ViewModel.Chats)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new FontIcon
            {
                Glyph = "", FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushes.Get("MuesliTextSecondaryBrush")
            });
            var title = new TextBlock
            {
                Text = chat.Title, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrushes.Get("MuesliTextPrimaryBrush")
            };
            Grid.SetColumn(title, 1);
            row.Children.Add(title);
            var when = new TextBlock
            {
                Text = chat.When, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushes.Get("MuesliTextTertiaryBrush")
            };
            Grid.SetColumn(when, 2);
            row.Children.Add(when);

            var button = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 40,
                Padding = new Thickness(8, 8, 8, 8), CornerRadius = new CornerRadius(8),
                Style = (Style)Application.Current.Resources["MuesliGhostButtonStyle"]
            };
            AutomationProperties.SetName(button, $"Open chat: {chat.Title}, {chat.When}");
            AutomationProperties.SetAutomationId(button, "ChatIndexRow");
            button.Click += (_, _) => ViewModel.OpenChat(chat.Id);
            IndexRows.Children.Add(button);
        }

        IndexHeading.Visibility = ViewModel.Chats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IndexEmptyText.Visibility = ViewModel.Chats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderContext()
    {
        ContextChips.Children.Clear();
        ContextScroll.Visibility = ViewModel.ContextMeetings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var meeting in ViewModel.ContextMeetings)
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            chip.Children.Add(new FontIcon
            {
                Glyph = "", FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushes.Get("MuesliTextSecondaryBrush")
            });
            chip.Children.Add(new TextBlock
            {
                Text = meeting.Title, FontSize = 12, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrushes.Get("MuesliTextPrimaryBrush")
            });
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 9 }, Width = 22, Height = 22, MinWidth = 22, MinHeight = 22,
                Padding = new Thickness(0), IsEnabled = !ViewModel.IsBusy,
                Style = (Style)Application.Current.Resources["MuesliGhostButtonStyle"]
            };
            AutomationProperties.SetName(remove, $"Remove {meeting.Title} from this chat");
            AutomationProperties.SetAutomationId(remove, "MeetingChatRemoveMeetingButton");
            ToolTipService.SetToolTip(remove, "Remove from this chat");
            remove.Click += (_, _) => ViewModel.RemoveMeeting(meeting.Id);
            chip.Children.Add(remove);
            var border = new Border
            {
                Child = chip, Height = 30, Padding = new Thickness(10, 0, 4, 0), CornerRadius = new CornerRadius(8),
                Background = ThemeBrushes.Get("MuesliAccentMutedBrush")
            };
            ToolTipService.SetToolTip(border, $"{meeting.Title} · {meeting.When}");
            AutomationProperties.SetName(border, $"{meeting.Title}, {meeting.When}");
            ContextChips.Children.Add(border);
        }
    }

    private void MeetingPicker_Opening(object? sender, object e)
    {
        MeetingSearchBox.Text = "";
        ShowMeetingChoices();
        DispatcherQueue.TryEnqueue(() => MeetingSearchBox.Focus(FocusState.Programmatic));
    }

    private void MeetingSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ShowMeetingChoices();

    private void ShowMeetingChoices()
    {
        MeetingChoicesList.Items.Clear();
        foreach (var meeting in ViewModel.MeetingChoices(MeetingSearchBox.Text))
        {
            var row = new StackPanel { Spacing = 1, Padding = new Thickness(0, 4, 0, 4), Tag = meeting.Id };
            row.Children.Add(new TextBlock { Text = meeting.Title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(new TextBlock
            {
                Text = meeting.When, FontSize = 11, Foreground = ThemeBrushes.Get("MuesliTextSecondaryBrush")
            });
            AutomationProperties.SetName(row, $"{meeting.Title}, {meeting.When}");
            MeetingChoicesList.Items.Add(row);
        }

        NoMeetingChoicesText.Visibility = MeetingChoicesList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The picker stays open after a pick so several meetings can be added in one go.</summary>
    private void MeetingChoicesList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FrameworkElement { Tag: string meetingId }) return;
        ViewModel.AddMeeting(meetingId);
        if (ViewModel.CanAddMeeting) ShowMeetingChoices();
        else MeetingPicker.Hide();
    }

    private UIElement TurnView(MeetingChatTurnItem turn)
    {
        var view = new StackPanel { Spacing = 8 };
        AutomationProperties.SetName(view, $"Question: {turn.Question}");

        var question = new TextBlock
        {
            Text = turn.Question, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 14,
            Foreground = ThemeBrushes.Get("MuesliTextPrimaryBrush")
        };
        view.Children.Add(new Border
        {
            Child = question, HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 620,
            Padding = new Thickness(14, 9, 14, 9), CornerRadius = new CornerRadius(16),
            Background = ThemeBrushes.Get("MuesliAccentMutedBrush")
        });

        if (turn.HasAnswer)
        {
            view.Children.Add(AnswerView(turn));
            if (turn.Citations.Count > 0) view.Children.Add(SourcesView(turn));
            view.Children.Add(AnswerFooter(turn));
        }
        else if (turn.StatusText.Length > 0)
        {
            var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            status.Children.Add(new TextBlock
            {
                Text = turn.StatusText, TextWrapping = TextWrapping.Wrap, FontSize = 13, MaxWidth = 560,
                VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrushes.Get("MuesliTextSecondaryBrush")
            });
            if (turn.CanRetry)
            {
                var retry = new Button
                {
                    Content = "Retry", MinHeight = 28, Padding = new Thickness(10, 3, 10, 3),
                    Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"]
                };
                AutomationProperties.SetAutomationId(retry, "MeetingChatRetryButton");
                retry.Click += (_, _) => ViewModel.RetryCommand.Execute(turn.Id);
                status.Children.Add(retry);
            }

            view.Children.Add(status);
        }

        return view;
    }

    private RichTextBlock AnswerView(MeetingChatTurnItem turn)
    {
        var answer = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 14, LineHeight = 21,
            Foreground = ThemeBrushes.Get("MuesliTextPrimaryBrush")
        };
        AutomationProperties.SetAutomationId(answer, "MeetingChatAnswer");
        foreach (var line in turn.AnswerLines)
        {
            var paragraph = new Paragraph { Margin = new Thickness(0, line.Heading > 0 ? 8 : 0, 0, 4) };
            foreach (var run in line.Runs)
            {
                var text = new Run
                {
                    Text = run.Text,
                    FontWeight = run.Bold || line.Heading > 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    FontStyle = run.Italic ? global::Windows.UI.Text.FontStyle.Italic : global::Windows.UI.Text.FontStyle.Normal
                };
                if (line.Heading > 0) text.FontSize = line.Heading == 1 ? 18 : 16;
                if (run.Code) text.FontFamily = new FontFamily("Consolas");

                var citation = run.Link is { } link && link.StartsWith(MeetingChatAnswerFormatter.CitationScheme, StringComparison.Ordinal)
                    ? turn.Citations.FirstOrDefault(item => string.Equals(
                        item.Key, link[MeetingChatAnswerFormatter.CitationScheme.Length..], StringComparison.OrdinalIgnoreCase))
                    : null;
                if (citation is null)
                {
                    paragraph.Inlines.Add(text);
                    continue;
                }

                // The only links in an answer: the formatter removed any the model wrote.
                var hyperlink = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
                text.Text = $"[{run.Text}]";
                text.FontSize = 12;
                hyperlink.Inlines.Add(text);
                hyperlink.Click += (_, _) => ShowCitation(citation, answer);
                paragraph.Inlines.Add(hyperlink);
            }

            answer.Blocks.Add(paragraph);
        }

        return answer;
    }

    /// <summary>
    /// The same citations as buttons under the answer: a larger target than an inline number, and
    /// reachable by keyboard and screen reader in order.
    /// </summary>
    private UIElement SourcesView(MeetingChatTurnItem turn)
    {
        var sources = new StackPanel { Spacing = 4 };
        for (var index = 0; index < turn.Citations.Count; index++)
        {
            var citation = turn.Citations[index];
            var label = $"[{index + 1}] {SourceLabel(citation, turn)}";
            var button = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
                MinHeight = 26, Padding = new Thickness(8, 2, 8, 2), HorizontalAlignment = HorizontalAlignment.Left,
                Style = (Style)Application.Current.Resources["MuesliGhostButtonStyle"]
            };
            AutomationProperties.SetName(button, $"Source {index + 1}: {SourceLabel(citation, turn)}");
            AutomationProperties.SetAutomationId(button, "MeetingChatSourceButton");
            button.Click += (_, _) => ShowCitation(citation, button);
            sources.Children.Add(button);
        }

        return sources;
    }

    /// <summary>Names the meeting too when an answer draws on more than one.</summary>
    private string SourceLabel(MeetingChatCitation citation, MeetingChatTurnItem turn)
    {
        var label = MeetingChatAnswerFormatter.CitationLabel(citation);
        var several = turn.Citations.Select(item => item.MeetingId).Distinct(StringComparer.Ordinal).Skip(1).Any();
        var title = several ? ViewModel.MeetingTitle(citation.MeetingId) : "";
        return title.Length > 0 ? $"{title} · {label}" : label;
    }

    private UIElement AnswerFooter(MeetingChatTurnItem turn)
    {
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var copy = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 12 }, Width = 28, Height = 28, MinWidth = 28, MinHeight = 28,
            Padding = new Thickness(0), Style = (Style)Application.Current.Resources["MuesliGhostButtonStyle"]
        };
        AutomationProperties.SetName(copy, "Copy answer with sources");
        AutomationProperties.SetAutomationId(copy, "MeetingChatCopyButton");
        ToolTipService.SetToolTip(copy, "Copy answer with sources");
        copy.Click += async (_, _) => await LiveTranscriptFeed.CopyAsync(copy, turn.PlainText);
        footer.Children.Add(copy);
        footer.Children.Add(new TextBlock
        {
            Text = turn.ProviderLabel, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrushes.Get("MuesliTextTertiaryBrush")
        });
        return footer;
    }

    private void ShowCitation(MeetingChatCitation citation, FrameworkElement anchor)
    {
        var content = new StackPanel { Spacing = 8, MaxWidth = 380 };
        var meetingTitle = ViewModel.MeetingTitle(citation.MeetingId);
        if (meetingTitle.Length > 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = meetingTitle, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushes.Get("MuesliTextPrimaryBrush")
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = MeetingChatAnswerFormatter.CitationLabel(citation), FontSize = 12, FontWeight = FontWeights.SemiBold,
            Foreground = ThemeBrushes.Get("MuesliTextSecondaryBrush")
        });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = citation.Excerpt, TextWrapping = TextWrapping.Wrap, FontSize = 13, IsTextSelectionEnabled = true }
        });
        var open = new Button
        {
            Content = citation.Kind == MeetingChatPassageKind.Transcript ? "Open in transcript" : "Open in notes",
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"], MinHeight = 30, Padding = new Thickness(12, 4, 12, 4)
        };
        AutomationProperties.SetAutomationId(open, "MeetingChatOpenSourceButton");
        content.Children.Add(open);
        var flyout = new Flyout { Content = content };
        open.Click += (_, _) =>
        {
            flyout.Hide();
            // The meeting page opens on the cited passage; its Back button returns here.
            if (!ViewModel.MeetingExists(citation.MeetingId)) ViewModel.ReportMeetingGone();
            else (App.Window as MainWindow)?.ShellPage?.OpenMeetingAt(citation);
        };
        flyout.ShowAt(anchor);
    }

    /// <summary>The whole card is the field: a click anywhere on it that is not a control starts typing.</summary>
    private void ComposerCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ComposerCard) && QuestionBox.IsEnabled) FocusQuestion();
    }

    /// <summary>
    /// Providers, and under those that have a list of models, the models. Each provider's tooltip
    /// says where it sends meeting text, in the words Settings uses.
    /// </summary>
    private void ModelButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight };
        foreach (var provider in ViewModel.ProviderChoices())
        {
            if (provider.Models.Count == 0)
            {
                var item = new RadioMenuFlyoutItem { Text = provider.Name, GroupName = "ChatProvider", IsChecked = provider.IsCurrent };
                item.Click += (_, _) => ViewModel.ChooseProvider(provider.Id, null);
                ToolTipService.SetToolTip(item, provider.Disclosure);
                AutomationProperties.SetAutomationId(item, $"MeetingChatProvider_{provider.Id}");
                menu.Items.Add(item);
                continue;
            }

            var group = new MenuFlyoutSubItem { Text = provider.IsCurrent ? $"{provider.Name}  ✓" : provider.Name };
            ToolTipService.SetToolTip(group, provider.Disclosure);
            AutomationProperties.SetName(group, provider.IsCurrent ? $"{provider.Name}, selected" : provider.Name);
            AutomationProperties.SetAutomationId(group, $"MeetingChatProvider_{provider.Id}");
            foreach (var model in provider.Models)
            {
                var item = new RadioMenuFlyoutItem
                {
                    Text = model.Label, GroupName = $"ChatModel_{provider.Id}",
                    IsChecked = provider.IsCurrent && model.Id == provider.CurrentModelId
                };
                item.Click += (_, _) => ViewModel.ChooseProvider(provider.Id, model.Id);
                group.Items.Add(item);
            }

            menu.Items.Add(group);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var settings = new MenuFlyoutItem { Text = "AI settings…" };
        AutomationProperties.SetAutomationId(settings, "MeetingChatAiSettingsItem");
        settings.Click += OpenSettings_Click;
        menu.Items.Add(settings);
        menu.ShowAt(ModelButton);
    }

    private void QuestionBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var shift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
        if (shift) return;
        // Enter never adds a line: it sends, or does nothing while there is nothing to send.
        e.Handled = true;
        if (ViewModel.SendCommand.CanExecute(null)) ViewModel.SendCommand.Execute(null);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) =>
        (App.Window as MainWindow)?.ShellPage?.NavigateTo("settings");
}
