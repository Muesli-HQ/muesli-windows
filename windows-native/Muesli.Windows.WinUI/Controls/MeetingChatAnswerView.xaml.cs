using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatAnswerView : UserControl
{
    private const string CitationScheme = "muesli-citation:///";
    private const double BlockGap = 6;
    private const double BlankLineGap = 10;
    private const double IndentWidth = 20;
    private const double BulletWidth = 18;
    private const double NumberWidth = 28;
    private const double MinCellWidth = 90;
    private const double MaxCellWidth = 260;
    private const string BulletMarker = "\u2022";

    private IReadOnlyList<MeetingChatCitation> _citations = [];
    private string _source = "";

    public MeetingChatAnswerView() => InitializeComponent();

    public event Action<MeetingChatCitation, FrameworkElement>? CitationInvoked;

    public bool IsSecondary { get; set; }

    public void Show(string raw, IReadOnlyList<MeetingChatCitation> citations)
    {
        if (raw == _source && ReferenceEquals(citations, _citations)) return;
        _source = raw;
        _citations = citations;
        Document.Children.Clear();
        RichTextBlock? text = null;
        var gap = 0d;
        foreach (var block in MeetingNotesBlocks.Parse(WithCitationLinks(MeetingChatClient.DisplayText(raw), citations)))
        {
            if (block.Kind == MeetingNotesBlockKind.Blank) { gap = BlankLineGap; continue; }
            var top = Document.Children.Count == 0 ? 0 : Math.Max(gap, BlockGap);
            gap = 0;
            if (IsFlowing(block))
            {
                if (text is null)
                {
                    text = new RichTextBlock { Style = Named(IsSecondary ? "AnswerSmallTextStyle" : "AnswerTextStyle"), Margin = new Thickness(0, top, 0, 0) };
                    Document.Children.Add(text);
                    top = 0;
                }
                text.Blocks.Add(FlowingParagraph(block, text, top));
                continue;
            }
            text = null;
            var element = Standalone(block);
            element.Margin = new Thickness(0, block.Kind == MeetingNotesBlockKind.Heading && top > 0 ? top + BlockGap : top, 0, 0);
            Document.Children.Add(element);
        }
    }

    private static string WithCitationLinks(string markdown, IReadOnlyList<MeetingChatCitation> citations)
    {
        for (var index = 0; index < citations.Count; index++)
            markdown = markdown.Replace($"[[{citations[index].SourceKey}]]", $"[{index + 1}]({CitationScheme}{citations[index].SourceKey})", StringComparison.Ordinal);
        return markdown;
    }

    private static bool IsFlowing(MeetingNotesBlock block) => block.Kind is MeetingNotesBlockKind.Text
        or MeetingNotesBlockKind.Bullet or MeetingNotesBlockKind.Checklist or MeetingNotesBlockKind.Numbered;

    private Paragraph FlowingParagraph(MeetingNotesBlock block, RichTextBlock host, double top)
    {
        var (marker, gutter) = block.Kind switch
        {
            MeetingNotesBlockKind.Bullet => (BulletMarker, BulletWidth),
            MeetingNotesBlockKind.Checklist => (block.IsChecked ? "\u2611" : "\u2610", NumberWidth),
            MeetingNotesBlockKind.Numbered => (block.Marker, NumberWidth),
            _ => ("", 0d)
        };
        var paragraph = new Paragraph { Margin = new Thickness(block.Indent * IndentWidth + gutter, top, 0, 0), TextIndent = -gutter };
        if (gutter > 0)
            paragraph.Inlines.Add(new InlineUIContainer { Child = new TextBlock { Text = marker, Width = gutter, FontSize = host.FontSize, Foreground = host.Foreground, RenderTransform = new TranslateTransform { Y = 4 } } });
        AddRuns(paragraph.Inlines, block.Text, host);
        return paragraph;
    }

    private FrameworkElement Standalone(MeetingNotesBlock block) => block.Kind switch
    {
        MeetingNotesBlockKind.Heading => Heading(block),
        MeetingNotesBlockKind.Rule => new Border { Style = Named("AnswerRuleStyle") },
        MeetingNotesBlockKind.Code => new Border { Style = Named("AnswerCodeBoxStyle"), Child = new TextBlock { Style = Named("AnswerCodeStyle"), Text = block.Text } },
        MeetingNotesBlockKind.Table => Table(block),
        _ => new Border { Style = Named("AnswerQuoteStyle"), Child = Paragraph(block.Text, "AnswerTextStyle") }
    };

    private RichTextBlock Heading(MeetingNotesBlock block)
    {
        var heading = Paragraph(block.Text, block.Level <= 2 && !IsSecondary ? "AnswerTitleStyle" : "AnswerSectionStyle");
        AutomationProperties.SetHeadingLevel(heading, (AutomationHeadingLevel)Math.Clamp(block.Level, 1, 6));
        return heading;
    }

    private RichTextBlock Paragraph(string source, string style)
    {
        var text = new RichTextBlock { Style = Named(style) };
        var paragraph = new Paragraph();
        AddRuns(paragraph.Inlines, source, text);
        text.Blocks.Add(paragraph);
        return text;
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
                var cell = new Border
                {
                    Style = Named(row == 0 ? "AnswerHeaderCellStyle" : "AnswerCellStyle"), Child = Paragraph(block.Rows[row][column], row == 0 ? "AnswerSectionStyle" : "AnswerTextStyle"),
                    BorderThickness = new Thickness(column == 0 ? 0 : 1, row == 0 ? 0 : 1, 0, 0)
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        return new Border
        {
            Style = Named("AnswerTableStyle"),
            Child = new ScrollViewer
            {
                Content = grid, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };
    }

    private void AddRuns(InlineCollection inlines, string source, FrameworkElement host)
    {
        foreach (var run in MeetingNotesRichText.ParseInline(source))
        {
            if (Citation(run) is { } citation) inlines.Add(CitationLink(run, citation, host));
            else inlines.Add(Styled(run));
        }
    }

    private MeetingChatCitation? Citation(MeetingNoteRun run) =>
        run.Link is { } link && link.StartsWith(CitationScheme, StringComparison.Ordinal)
            ? _citations.FirstOrDefault(item => item.SourceKey == link[CitationScheme.Length..])
            : null;

    private Hyperlink CitationLink(MeetingNoteRun run, MeetingChatCitation citation, FrameworkElement host)
    {
        var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
        link.Inlines.Add(new Run { Text = $"[{run.Text}]" });
        ToolTipService.SetToolTip(link, $"{citation.Title} \u00B7 {citation.Kind.Label()}");
        AutomationProperties.SetName(link, $"Source {run.Text}, {citation.Title}");
        link.Click += (_, _) => CitationInvoked?.Invoke(citation, host);
        return link;
    }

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

    private Style Named(string key) => (Style)Resources[key];
}
