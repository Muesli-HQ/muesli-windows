using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Collections.ObjectModel;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>The dashboard and floating panel share the macOS speaker-bubble presentation.</summary>
public sealed class LiveTranscriptFeed : UserControl
{
    private const double BubbleGap = 6;
    private const double SpacerAndCopyWidth = 70;
    internal static readonly TimeSpan CopiedFeedback = TimeSpan.FromMilliseconds(1200);
    private static readonly global::Windows.UI.ViewManagement.UISettings Motion = new();
    private readonly LiveTranscriptFollowState _follow = new();
    private readonly Button _latest;
    private (string Transcript, string You, string Others) _received = ("", "", "");
    private ScrollViewer? _scroll;
    private bool _settling;
    private int _landingChecks;
    private bool _newestFirst;
    private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.None, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 8, 12, 8), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly StackPanel _feed = new() { Spacing = 6 };
    private readonly ObservableCollection<UIElement> _committed = [];
    private readonly TextBlock _waiting = new() { Text = "Waiting for speech…", FontSize = 14, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Grid _others;
    private readonly Grid _you;
    private TranscriptChatMessage[] _segments = [];
    public string CopyText { get; private set; } = "";
    public Action? OpenNotes { get; set; }

    public bool NewestFirst
    {
        get => _newestFirst;
        set
        {
            if (_newestFirst == value) return;
            _newestFirst = value;
            var segments = _segments;
            _segments = [];
            _committed.Clear();
            Arrange();
            Rebuild(segments);
        }
    }

    public Thickness FeedPadding
    {
        get => _list.Padding;
        set
        {
            _list.Padding = value;
            FitBubbles();
        }
    }

    public LiveTranscriptFeed()
    {
        _latest = LatestButton();
        Content = new Grid { Children = { _list, _latest } };
        _list.ItemsSource = _committed;
        _list.ItemContainerTransitions = [];
        _list.ContainerContentChanging += (_, args) =>
        {
            if (args.InRecycleQueue) return;
            if (args.Item is FrameworkElement { Tag: TranscriptChatMessage message })
            {
                AutomationProperties.SetName(args.ItemContainer, $"{message.Speaker}: {message.Text}");
                args.ItemContainer.Padding = new Thickness(0);
                args.ItemContainer.Margin = new Thickness(0, 0, 0, 6);
            }
        };
        _list.Loaded += (_, _) => AttachScroll();
        _list.SizeChanged += (_, _) => FitBubbles();
        Theme(_waiting, "Foreground", "MuesliTextTertiaryBrush");
        _others = Bubble("", false, true);
        _you = Bubble("", true, true);
        SetPartial(_others, "");
        SetPartial(_you, "");
        Arrange();
        AutomationProperties.SetName(_list, "Transcript");
    }

    private double BubbleMaxWidth => _list.ActualWidth <= 0 ? double.PositiveInfinity
        : Math.Max(1, _list.ActualWidth - _list.Padding.Left - _list.Padding.Right - SpacerAndCopyWidth);

    private void FitBubbles()
    {
        var width = BubbleMaxWidth;
        foreach (var row in _committed.OfType<Grid>().Append(_others).Append(_you)) BubbleOf(row).MaxWidth = width;
    }

    private static Border BubbleOf(Grid row) => row.Children.OfType<Border>().First();

    private void Arrange()
    {
        _feed.Margin = new Thickness(0, 0, 0, _newestFirst ? BubbleGap : 0);
        _list.Header = null;
        _list.Footer = null;
        _feed.Children.Clear();
        if (_newestFirst)
        {
            _feed.Children.Add(_waiting);
            _feed.Children.Add(_others);
            _feed.Children.Add(_you);
            _list.Header = _feed;
        }
        else
        {
            _feed.Children.Add(_others);
            _feed.Children.Add(_you);
            _list.Header = _waiting;
            _list.Footer = _feed;
        }
    }

    private Button LatestButton()
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 0, 8),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(button, "LiveTranscriptNewMessages");
        AutomationProperties.SetName(button, "Show new messages");
        button.Click += (_, _) => ShowLatest();
        return button;
    }

    private void AttachScroll()
    {
        if (_scroll is not null) return;
        _scroll = FindScroll(_list);
        if (_scroll is null) return;
        _scroll.ViewChanged += (_, args) =>
        {
            if (_settling || args.IsIntermediate) return;
            if (_landingChecks > 0 && DistanceFromLatest() > LiveTranscriptFollowState.FollowTolerance)
            {
                _landingChecks--;
                MoveToLatest(animate: false);
                return;
            }
            _landingChecks = 0;
            if (_follow.UpdateDistanceFromLatest(DistanceFromLatest())) Apply();
            RefreshLatestButton();
        };
        ScrollToLatest();
    }

    private double DistanceFromLatest() => _scroll is not { } scroll ? 0
        : _newestFirst ? scroll.VerticalOffset
        : scroll.ScrollableHeight - scroll.VerticalOffset;

    public void ShowLatest()
    {
        _follow.ShowLatest();
        Apply();
        ScrollToLatest();
        RefreshLatestButton();
    }

    private void RefreshLatestButton()
    {
        if (_latest.Visibility == Visibility.Collapsed && _follow.HasPendingUpdates)
        {
            _latest.VerticalAlignment = _newestFirst ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            _latest.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = _newestFirst ? "\uE74A" : "\uE74B", FontSize = 11 },
                    new TextBlock { Text = "New messages", FontSize = 13 }
                }
            };
        }
        _latest.Visibility = _follow.HasPendingUpdates ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool MoveToLatest(bool animate) =>
        _scroll is { } scroll && scroll.ChangeView(null, _newestFirst ? 0 : scroll.ScrollableHeight, null, !animate);

    private void ScrollToLatest()
    {
        _settling = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateLayout();
            _landingChecks = MoveToLatest(Motion.AnimationsEnabled) ? 2 : 0;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _settling = false);
        });
    }

    public void Update(LiveTranscriptSnapshot? snapshot, string fallback, string prefix = "")
    {
        var transcript = string.Join("\n", new[] { prefix.Trim(), (snapshot?.CommittedText ?? fallback).Trim() }.Where(value => value.Length > 0));
        var received = (transcript, snapshot?.PartialMicrophone.Trim() ?? "", snapshot?.PartialSystem.Trim() ?? "");
        if (received == _received) return;
        _received = received;
        CopyText = LiveTranscriptCopyContent.Text(_received.Transcript, _received.You, _received.Others);
        if (_follow.ReceiveUpdate())
        {
            Apply();
            ScrollToLatest();
        }
        RefreshLatestButton();
    }

    private void Apply()
    {
        var segments = TranscriptChatMessage.Parse(_received.Transcript);
        if (!_segments.SequenceEqual(segments)) Rebuild(segments);
        SetPartial(_you, _received.You);
        SetPartial(_others, _received.Others);
        _waiting.Visibility = segments.Length == 0 && _received.You.Length == 0 && _received.Others.Length == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Rebuild(TranscriptChatMessage[] segments)
    {
        var (head, tail) = MeetingBrowser.Unchanged(_segments, segments);
        for (var index = _segments.Length - tail - 1; index >= head; index--)
            _committed.RemoveAt(_newestFirst ? _committed.Count - 1 - index : index);
        // ponytail: one bubble per utterance; use a compiled DataTemplate if long histories stress memory.
        for (var index = head; index < segments.Length - tail; index++)
        {
            var segment = segments[index];
            var bubble = Bubble(segment.Text, segment.IsYou, false, segment.Speaker, segment.Timestamp);
            bubble.Tag = segment;
            _committed.Insert(_newestFirst ? _committed.Count - index : index, bubble);
        }
        _segments = segments;
    }

    /// <summary>Scrolls to one committed message, by its position in the transcript, and outlines it for a few seconds.</summary>
    public void Reveal(int index)
    {
        if (index < 0 || index >= _committed.Count) return;
        if (_committed[_newestFirst ? _committed.Count - 1 - index : index] is not Grid row) return;
        _list.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        var bubble = BubbleOf(row);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.3 });
            // A local value sits above the themed style; clearing it hands the border back to the theme.
            bubble.BorderBrush = ThemeBrushes.Get("MuesliAccentBrush");
            bubble.BorderThickness = new Thickness(2);
            await Task.Delay(4000);
            bubble.ClearValue(Border.BorderBrushProperty);
            bubble.BorderThickness = new Thickness(1);
        });
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroll) return scroll;
            if (FindScroll(child) is { } found) return found;
        }
        return null;
    }

    private static void SetPartial(Grid row, string text)
    {
        ((TextBlock)((StackPanel)BubbleOf(row).Child).Children[1]).Text = text;
        row.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Grid Bubble(string text, bool you, bool partial, string? speaker = null, string? timestamp = null)
    {
        var row = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = you ? new GridLength(1, GridUnitType.Star) : GridLength.Auto, MinWidth = you ? 40 : 0 });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = you ? GridLength.Auto : new GridLength(1, GridUnitType.Star), MinWidth = you ? 0 : 40 });
        // macOS LiveTranscriptBubble: "Speaker  12:34" in 10-point medium.
        var label = new TextBlock { Text = string.Join("  ", new[] { speaker ?? (partial ? you ? "You" : "Others" : null), timestamp }.Where(value => value is not null)),
            FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Medium };
        Theme(label, "Foreground", "MuesliTextTertiaryBrush");
        var body = new TextBlock { Text = text, FontSize = 13, FontStyle = partial ? global::Windows.UI.Text.FontStyle.Italic : global::Windows.UI.Text.FontStyle.Normal,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Theme(body, "Foreground", partial ? "MuesliTextSecondaryBrush" : "MuesliTextPrimaryBrush");
        var contents = new StackPanel { Spacing = 2 };
        contents.Children.Add(label); contents.Children.Add(body);
        label.Visibility = label.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var bubble = new Border { Child = contents, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6),
            BorderThickness = partial ? new Thickness(0) : new Thickness(1), HorizontalAlignment = you ? HorizontalAlignment.Right : HorizontalAlignment.Left };
        if (partial)
        {
            bubble.VerticalAlignment = VerticalAlignment.Top;
            // macOS partials: a fainter fill (accent 6% / surface 50%) under a dashed surfaceBorder outline.
            // The fill is a separate layer so its opacity does not dim the text.
            var fill = new Rectangle { RadiusX = 6, RadiusY = 6, IsHitTestVisible = false, Opacity = you ? 0.45 : 0.5,
                HorizontalAlignment = you ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            Theme(fill, "Fill", you ? "MuesliAccentMutedBrush" : "MuesliSurfacePrimaryBrush");
            var outline = new Rectangle { RadiusX = 6, RadiusY = 6, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false,
                HorizontalAlignment = you ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            Theme(outline, "Stroke", "MuesliBorderBrush");
            bubble.SizeChanged += (_, args) =>
            {
                fill.Width = outline.Width = args.NewSize.Width;
                fill.Height = outline.Height = args.NewSize.Height;
            };
            Grid.SetColumn(fill, you ? 2 : 0); row.Children.Add(fill);
            Grid.SetColumn(outline, you ? 2 : 0); row.Children.Add(outline);
        }
        else
        {
            Theme(bubble, "Background", you ? "MuesliAccentMutedBrush" : "MuesliSurfacePrimaryBrush", "BorderBrush", you ? "MuesliAccentMutedBrush" : "MuesliBorderBrush");
        }
        Grid.SetColumn(bubble, you ? 2 : 0); row.Children.Add(bubble);
        // macOS: a 40-point spacer, 6-point gaps, and an 18-point copy button beside each bubble.
        bubble.MaxWidth = BubbleMaxWidth;
        var copy = new Button { Content = new FontIcon { Glyph = "\uE8C8", FontSize = 9 }, Width = 18, Height = 18, MinWidth = 18, MinHeight = 18,
            Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0,
            Style = (Style)Application.Current.Resources["MuesliGhostButtonStyle"] };
        AutomationProperties.SetAutomationId(copy, "LiveTranscriptMessageCopy");
        AutomationProperties.SetName(copy, you ? "Copy your message" : "Copy others' message");
        ToolTipService.SetToolTip(copy, "Copy message");
        Grid.SetColumn(copy, 1); row.Children.Add(copy);
        row.PointerEntered += (_, _) => copy.Opacity = 1;
        row.PointerExited += (_, _) => { if (copy.FocusState == FocusState.Unfocused) copy.Opacity = 0; };
        copy.GotFocus += (_, _) => copy.Opacity = 1;
        copy.LostFocus += (_, _) => copy.Opacity = 0;
        copy.Click += async (_, _) => await CopyAsync(copy, body.Text);
        bubble.Tapped += (_, _) => OpenNotes?.Invoke();
        return row;
    }

    private static readonly Dictionary<string, Style> ThemedStyles = [];

    private static void Theme(FrameworkElement element, string property, string key, string? second = null, string? secondKey = null)
    {
        // XAML ThemeResource setters keep Light, Dark and High Contrast changes live.
        var extra = second is null ? "" : $"<Setter Property=\"{second}\" Value=\"{{ThemeResource {secondKey}}}\"/>";
        var markup = $"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"{element.GetType().Name}\"><Setter Property=\"{property}\" Value=\"{{ThemeResource {key}}}\"/>{extra}</Style>";
        if (!ThemedStyles.TryGetValue(markup, out var style))
            ThemedStyles[markup] = style = (Style)Microsoft.UI.Xaml.Markup.XamlReader.Load(markup);
        element.Style = style;
    }

    internal static async Task CopyAsync(Button button, string text)
    {
        if (!await TryCopyAsync(button, text)) return;
        var previous = button.Content;
        button.Content = new FontIcon { Glyph = "\uE73E", FontSize = previous is FontIcon icon ? icon.FontSize : 12,
            Foreground = ThemeBrushes.Get("MuesliSuccessTextBrush") };
        await Task.Delay(CopiedFeedback);
        button.Content = previous;
    }

    internal static async Task<bool> TryCopyAsync(FrameworkElement button, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            await App.Clipboard.SetTextAsync(text.Trim());
            return true;
        }
        catch (Exception exception)
        {
            new Flyout { Content = new TextBlock { Text = $"Could not copy: {Services.WinUiClipboardService.DescribeFailure(exception)}",
                MaxWidth = 280, TextWrapping = TextWrapping.Wrap } }.ShowAt(button);
            return false;
        }
    }
}
