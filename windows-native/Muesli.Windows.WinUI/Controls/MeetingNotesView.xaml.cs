using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingNotesView : UserControl
{
    private const double MarkerWidth = 22;
    private const double NumberWidth = 30;
    private const double NumberTextGap = 8;
    private const double IndentWidth = 20;
    private const double BlockGap = 4;
    private const double BlankLineGap = 10;
    private const double AfterHeadingGap = 6;
    private const double MinCellWidth = 110;
    private const double MaxCellWidth = 240;
    private const double CheckBoxDrop = 6;
    private const double BulletRise = 4;

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MeetingNotesView), new PropertyMetadata("", MarkdownChanged));

    public static readonly DependencyProperty AliasesProperty = DependencyProperty.Register(
        nameof(Aliases), typeof(IReadOnlyDictionary<string, string>), typeof(MeetingNotesView),
        new PropertyMetadata(null, (view, _) => ((MeetingNotesView)view).Render()));

    public static readonly DependencyProperty HighlightedLineProperty = DependencyProperty.Register(
        nameof(HighlightedLine), typeof(int), typeof(MeetingNotesView),
        new PropertyMetadata(-1, (view, _) => ((MeetingNotesView)view).Render()));

    private string _rendered = "";
    private FrameworkElement? _highlight;

    public MeetingNotesView() => InitializeComponent();

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public IReadOnlyDictionary<string, string>? Aliases
    {
        get => (IReadOnlyDictionary<string, string>?)GetValue(AliasesProperty);
        set => SetValue(AliasesProperty, value);
    }

    public int HighlightedLine
    {
        get => (int)GetValue(HighlightedLineProperty);
        set => SetValue(HighlightedLineProperty, value);
    }

    public Func<string, bool>? SaveMarkdown { get; set; }

    public void ScrollToHighlight() => DispatcherQueue.TryEnqueue(() =>
        _highlight?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = false }));

    private static void MarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (MeetingNotesView)sender;
        if ((string?)args.NewValue != view._rendered) view.Render();
    }

    private void Render()
    {
        _rendered = Markdown ?? "";
        _highlight = null;
        Document.Children.Clear();
        RichTextBlock? paragraphs = null;
        var gap = 0d;
        var afterHeading = false;
        foreach (var block in MeetingNotesBlocks.Parse(_rendered))
        {
            if (block.Kind == MeetingNotesBlockKind.Blank)
            {
                gap = Math.Max(gap, afterHeading ? 0 : BlankLineGap);
                continue;
            }
            var top = Document.Children.Count == 0 && paragraphs is null ? 0 : gap + (afterHeading ? AfterHeadingGap : BlockGap);
            gap = 0;
            afterHeading = false;
            var highlighted = block.Covers(HighlightedLine);
            if (IsParagraph(block) && !highlighted)
            {
                if (paragraphs is null)
                {
                    paragraphs = new RichTextBlock { Style = Named("NotesParagraphStyle"), Margin = new Thickness(0, top, 0, 0) };
                    Document.Children.Add(paragraphs);
                    top = 0;
                }
                paragraphs.Blocks.Add(Paragraph(block, top));
                continue;
            }
            paragraphs = null;
            var element = Element(block);
            if (highlighted) element = _highlight = new Border { Style = Named("NotesHighlightStyle"), Margin = new Thickness(-8, 0, -8, 0), Child = element };
            element.Margin = new Thickness(element.Margin.Left, top + (Document.Children.Count == 0 ? 0 : HeadingLead(block)), element.Margin.Right, 0);
            Document.Children.Add(element);
            afterHeading = block.Kind == MeetingNotesBlockKind.Heading;
        }
    }

    private static bool IsParagraph(MeetingNotesBlock block) => block.Kind is MeetingNotesBlockKind.Text
        or MeetingNotesBlockKind.Bullet or MeetingNotesBlockKind.Checklist or MeetingNotesBlockKind.Numbered;

    private static double HeadingLead(MeetingNotesBlock block) =>
        block.Kind != MeetingNotesBlockKind.Heading ? 0 : block.Level == 1 ? 8 : block.Level == 2 ? 12 : 4;

    private FrameworkElement Element(MeetingNotesBlock block) => block.Kind switch
    {
        MeetingNotesBlockKind.Heading => Heading(block),
        MeetingNotesBlockKind.Rule => new Border { Style = Named("NotesRuleStyle") },
        MeetingNotesBlockKind.Code => new Border { Style = Named("NotesCodeBoxStyle"), Child = new TextBlock { Style = Named("NotesCodeStyle"), Text = block.Text } },
        MeetingNotesBlockKind.Quote => new Border { Style = Named("NotesQuoteBarStyle"), Child = Text(block, "NotesQuoteStyle") },
        MeetingNotesBlockKind.Table => Table(block),
        _ => Text(block, "NotesParagraphStyle")
    };

    private RichTextBlock Text(MeetingNotesBlock block, string style)
    {
        var text = new RichTextBlock { Style = Named(style) };
        text.Blocks.Add(Paragraph(block, 0));
        return text;
    }

    private TextBlock Heading(MeetingNotesBlock block)
    {
        var heading = new TextBlock
        {
            Style = Named(block.Level switch { 1 => "NotesTitleStyle", 2 => "NotesSectionStyle", _ => "NotesSubsectionStyle" })
        };
        AddRuns(heading.Inlines, block.Text);
        AutomationProperties.SetHeadingLevel(heading, (AutomationHeadingLevel)Math.Min(block.Level, 6));
        return heading;
    }

    private Paragraph Paragraph(MeetingNotesBlock block, double top)
    {
        var gutter = block.Kind switch
        {
            MeetingNotesBlockKind.Bullet or MeetingNotesBlockKind.Checklist => MarkerWidth,
            MeetingNotesBlockKind.Numbered => NumberWidth,
            _ => 0
        };
        var paragraph = new Paragraph { Margin = new Thickness(block.Indent * IndentWidth + gutter, top, 0, 0), TextIndent = -gutter };
        if (gutter > 0) paragraph.Inlines.Add(new InlineUIContainer { Child = Marker(block) });
        AddRuns(paragraph.Inlines, block.Text);
        return paragraph;
    }

    private FrameworkElement Marker(MeetingNotesBlock block)
    {
        switch (block.Kind)
        {
            case MeetingNotesBlockKind.Checklist:
                var box = new CheckBox { Style = Named("NotesCheckBoxStyle"), IsChecked = block.IsChecked, RenderTransform = new TranslateTransform { Y = CheckBoxDrop } };
                AutomationProperties.SetName(box, string.Concat(MeetingNotesRichText.ParseInline(Aliased(block.Text)).Select(run => run.Text)));
                box.Click += (_, _) => Tick(box, block.Line);
                return box;
            case MeetingNotesBlockKind.Numbered:
                return new TextBlock
                {
                    Style = Named("NotesNumberStyle"), Text = block.Marker, Width = NumberWidth - NumberTextGap,
                    Margin = new Thickness(0, 0, NumberTextGap, 0)
                };
            default:
                var dot = new Ellipse { Style = Named("NotesBulletStyle"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(BulletRise, 0, 0, BulletRise) };
                return new Grid { Width = MarkerWidth, Children = { dot } };
        }
    }

    private void Tick(CheckBox box, int line)
    {
        var before = _rendered;
        _rendered = MeetingNotesBlocks.SetChecked(before, line, box.IsChecked == true);
        if (SaveMarkdown?.Invoke(_rendered) == true) return;
        _rendered = before;
        box.IsChecked = box.IsChecked != true;
    }

    private Border Table(MeetingNotesBlock block)
    {
        var grid = new Grid();
        foreach (var _ in block.Rows[0]) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = MinCellWidth, MaxWidth = MaxCellWidth });
        for (var row = 0; row < block.Rows.Count; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < block.Rows[row].Count; column++)
            {
                var text = new TextBlock { Style = Named(row == 0 ? "NotesHeaderCellStyle" : "NotesCellStyle") };
                AddRuns(text.Inlines, block.Rows[row][column]);
                var cell = new Border
                {
                    Style = Named(row == 0 ? "NotesHeaderCellBoxStyle" : "NotesCellBoxStyle"), Child = text,
                    BorderThickness = new Thickness(column == 0 ? 0 : 1, row == 0 ? 0 : 1, 0, 0)
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new Border
        {
            Style = Named("NotesTableStyle"),
            Child = new ScrollViewer
            {
                Content = grid, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };
    }

    private void AddRuns(InlineCollection inlines, string source)
    {
        foreach (var run in MeetingNotesRichText.ParseInline(Aliased(source)))
        {
            if (run.Link is { } link && WebAddress(link) is { } address) inlines.Add(Link(run, address));
            else if (run.Code || run.Link is not null) inlines.Add(Styled(run));
            else AddLinkedText(inlines, run);
        }
    }

    private static void AddLinkedText(InlineCollection inlines, MeetingNoteRun run)
    {
        var start = 0;
        foreach (Match match in PlainAddress().Matches(run.Text))
        {
            if (WebAddress(match.Value) is not { } address) continue;
            if (match.Index > start) inlines.Add(Styled(run with { Text = run.Text[start..match.Index] }));
            inlines.Add(Link(run with { Text = match.Value }, address));
            start = match.Index + match.Length;
        }
        if (start < run.Text.Length) inlines.Add(Styled(run with { Text = run.Text[start..] }));
    }

    private static Hyperlink Link(MeetingNoteRun run, Uri address)
    {
        var link = new Hyperlink { NavigateUri = address };
        link.Inlines.Add(Styled(run));
        ToolTipService.SetToolTip(link, address.AbsoluteUri);
        return link;
    }

    private static Uri? WebAddress(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" or "mailto" ? address : null;

    private static Run Styled(MeetingNoteRun run)
    {
        var text = new Run { Text = run.Text };
        if (run.Bold) text.FontWeight = FontWeights.Bold;
        if (run.Italic) text.FontStyle = global::Windows.UI.Text.FontStyle.Italic;
        var family = run.Code ? "MuesliMonoFontFamily"
            : run.Bold && run.Italic ? "MuesliFontFamilyBoldItalic"
            : run.Bold ? "MuesliFontFamilyBold"
            : run.Italic ? "MuesliFontFamilyItalic" : null;
        if (family is not null) text.FontFamily = (FontFamily)Application.Current.Resources[family];
        return text;
    }

    private string Aliased(string text) => Aliases is { Count: > 0 } aliases ? SpeakerAliasService.ApplyToNotes(text, aliases) : text;

    private Style Named(string key) => (Style)Resources[key];

    [GeneratedRegex(@"https?://[^\s<>()]+[^\s<>().,;:!?'""]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainAddress();
}
