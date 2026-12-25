using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;
using Microsoft.UI.Text;
using System.Text.RegularExpressions;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>Native selection, rich formatting and undo, with Markdown as the only persisted value.</summary>
public sealed partial class MarkdownNotesEditor : RichEditBox
{
    private const float PointsPerPixel = 0.75f;
    private const float LineSpacing = 1.1f;
    private const float TextSpaceAfter = 3;
    private const float HeadingSpaceAfter = 4;
    private const float SpaceWidth = 0.257f;
    private const float BulletWidth = 0.781f;
    private const float CheckBoxWidth = 1.135f;
    private const float DigitWidth = 0.6f;
    private const float HeadingThreshold = 1.02f;
    private const int TitleWeight = 700;
    private const int HeadingWeight = 600;
    private const string CodeFont = "Consolas";
    private const string CheckBoxFont = "Segoe UI Symbol";
    private const string Bullet = "• ";
    private const string OpenBox = "☐ ";
    private const string TickedBox = "☑ ";
    private static readonly float[] HeadingRatios = [1.73f, 1.2f, 1.12f, 1.09f, 1.06f, 1.03f];
    private static readonly string[] FlatBrushes =
    [
        "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
        "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled"
    ];

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown), typeof(string),
        typeof(MarkdownNotesEditor), new PropertyMetadata("", MarkdownChanged));
    public string Markdown { get => (string)GetValue(MarkdownProperty); set => SetValue(MarkdownProperty, value); }
    private bool _applying;
    private bool _undoing;
    private bool _isFlat;
    private bool _awaitingLayout;
    private string _published = "";
    private string _source = "";
    private IReadOnlyList<string> _shown = [""];

    public MarkdownNotesEditor()
    {
        FontSize = 15; Padding = new Thickness(16, 14, 16, 14); AcceptsReturn = true;
        TextWrapping = TextWrapping.Wrap;
        DisabledFormattingAccelerators = DisabledFormattingAccelerators.Underline;
        TextChanged += (_, _) => Publish();
        PreviewKeyDown += HandleKey;
        Paste += PasteMarkdown;
        Tapped += TickTappedBox;
        LostFocus += (_, _) => Publish();
        ActualThemeChanged += (_, _) => Render(_published);
    }

    // Applying the control's template resets the character sizes set before it, so headings turned into
    // bold text, and the notes were saved that way just from being opened.
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_awaitingLayout) return;
        _awaitingLayout = true;
        LayoutUpdated += RenderAfterLayout;
    }

    private void RenderAfterLayout(object? sender, object args)
    {
        LayoutUpdated -= RenderAfterLayout;
        _awaitingLayout = false;
        Render(_published);
    }

    public bool IsFlat
    {
        get => _isFlat;
        set
        {
            _isFlat = value;
            if (!value) return;
            var clear = new SolidColorBrush(Colors.Transparent);
            foreach (var key in FlatBrushes) Resources[key] = clear;
            Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
            Background = clear;
            BorderThickness = new Thickness(0);
            Padding = new Thickness(0, 0, 12, 24);
        }
    }

    private float BodySize => (float)FontSize * PointsPerPixel;

    private static void MarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var editor = (MarkdownNotesEditor)sender;
        var markdown = (string?)args.NewValue ?? "";
        if (markdown == editor._published) return;
        editor.Render(markdown);
    }

    private void Render(string markdown)
    {
        _applying = true;
        // A read-only RichEditBox rejects Document.SetText with E_ACCESSDENIED. Thrown from an x:Bind
        // update, that aborted every later binding on the page (title, folder, metadata stayed blank).
        var readOnly = IsReadOnly;
        IsReadOnly = false;
        try
        {
            var lines = Parse(markdown);
            Document.SetText(TextSetOptions.None, TextOf(lines));
            Style(0, lines);
            Document.Selection.SetRange(0, 0);
            Document.ClearUndoRedoHistory();
            _source = _published = markdown;
            _shown = ReadLines();
        }
        finally
        {
            IsReadOnly = readOnly;
            _applying = false;
        }
    }

    private static MeetingNoteLine[] Parse(string markdown) =>
        TextLines.Split(markdown).Select(line => MeetingNotesRichText.ParseLine(line.Text)).ToArray();

    private static string TextOf(IEnumerable<MeetingNoteLine> lines) =>
        string.Join("\r", lines.Select(line => string.Concat(line.Runs.Select(run => run.Text))));

    private void Style(int position, IReadOnlyList<MeetingNoteLine> lines)
    {
        var body = Document.GetDefaultCharacterFormat();
        foreach (var line in lines)
        {
            var start = position;
            var length = line.Runs.Sum(run => run.Text.Length);
            Document.GetRange(start, start + length).CharacterFormat.SetClone(body);
            foreach (var run in line.Runs)
            {
                var range = Document.GetRange(position, position + run.Text.Length);
                if (line.Heading > 0) range.CharacterFormat.Size = HeadingSize(line.Heading);
                if (line.Heading > 0) range.CharacterFormat.Weight = WeightOf(line.Heading);
                else if (run.Bold) range.CharacterFormat.Bold = FormatEffect.On;
                if (run.Italic) range.CharacterFormat.Italic = FormatEffect.On;
                if (run.Code) range.CharacterFormat.Name = CodeFont;
                if (run.Link is { } link) range.Link = $"\"{link.Replace("\"", "") }\"";
                position += run.Text.Length;
            }
            StyleParagraph(start, line.Heading > 0);
            position++;
        }
    }

    private void StyleParagraph(int start, bool heading)
    {
        var paragraph = Document.GetRange(start, start);
        paragraph.Expand(TextRangeUnit.Paragraph);
        paragraph.GetText(TextGetOptions.None, out var text);
        var item = ListItem().Match(text);
        var format = paragraph.ParagraphFormat;
        var hanging = 0f;
        var left = 0f;
        if (item.Success && !heading)
        {
            var marker = item.Groups["marker"].Value;
            hanging = BodySize * (item.Groups["indent"].Length * SpaceWidth + marker switch
            {
                Bullet => BulletWidth,
                OpenBox or TickedBox => CheckBoxWidth,
                _ => (marker.Length - 2) * DigitWidth + 0.228f + SpaceWidth
            });
            var gutter = item.Groups["number"].Success ? MeetingNotesView.NumberWidth : MeetingNotesView.MarkerWidth;
            var column = MeetingNotesBlocks.IndentOf(item.Groups["indent"].Value) * MeetingNotesView.IndentWidth + gutter;
            left = Math.Max(hanging, (float)column * PointsPerPixel);
            if (marker is OpenBox or TickedBox)
            {
                var box = paragraph.StartPosition + item.Groups["marker"].Index;
                Document.GetRange(box, box + marker.Length).CharacterFormat.Name = CheckBoxFont;
            }
        }
        format.SetIndents(-hanging, left, 0);
        format.SetLineSpacing(LineSpacingRule.Multiple, LineSpacing);
        format.SpaceAfter = heading ? HeadingSpaceAfter : TextSpaceAfter;
    }

    private static int WeightOf(int heading) => heading == 1 ? TitleWeight : HeadingWeight;

    private float HeadingSize(int level) => BodySize * HeadingRatios[level - 1];

    private int HeadingAt(int start)
    {
        var ratio = Document.GetRange(start, start + 1).CharacterFormat.Size / BodySize;
        return ratio < HeadingThreshold ? 0
            : Array.IndexOf(HeadingRatios, HeadingRatios.MinBy(heading => Math.Abs(heading - ratio))) + 1;
    }

    private void Publish()
    {
        if (_applying || IsReadOnly || _awaitingLayout) return;
        if (!_undoing)
        {
            try { PromoteTypedMarkdown(); }
            catch (RegexMatchTimeoutException) { /* Preserve literal writing if a paragraph exceeds the formatting budget. */ }
        }
        _undoing = false;
        var markdown = TextLines.Merge(_source, _shown, ReadLines());
        if (markdown == _published) return;
        _published = markdown;
        _applying = true;
        try { Markdown = markdown; }
        finally { _applying = false; }
    }

    private List<string> ReadLines()
    {
        Document.GetText(TextGetOptions.None, out var full);
        if (full.EndsWith('\r')) full = full[..^1]; // TOM supplies one implicit final paragraph.
        var lines = new List<string>();
        var start = 0;
        foreach (var text in full.Split('\r'))
        {
            var runs = new List<MeetingNoteRun>();
            var heading = text.Length > 0 ? HeadingAt(start) : 0;
            for (var pos = start; pos < start + text.Length;)
            {
                var range = Document.GetRange(pos, pos);
                range.MoveEnd(TextRangeUnit.CharacterFormat, 1);
                var end = Math.Clamp(range.EndPosition, pos + 1, start + text.Length);
                range.SetRange(pos, end);
                range.GetText(TextGetOptions.None, out var value);
                var format = range.CharacterFormat;
                var link = range.Link.Trim('"');
                runs.Add(new(value, heading == 0 && format.Bold == FormatEffect.On, format.Italic == FormatEffect.On,
                    format.Name == CodeFont, link.Length == 0 ? null : link));
                pos = end;
            }
            lines.Add(MeetingNotesRichText.SerializeLine(new(heading, runs)));
            start += text.Length + 1;
        }
        return lines;
    }

    private void Edit(Action change)
    {
        _applying = true;
        Document.BeginUndoGroup();
        try { change(); }
        finally { Document.EndUndoGroup(); _applying = false; }
        Publish();
    }

    private (int Start, string Text) ParagraphAt(int position)
    {
        var paragraph = Document.GetRange(position, position);
        paragraph.Expand(TextRangeUnit.Paragraph);
        paragraph.GetText(TextGetOptions.None, out var text);
        return (paragraph.StartPosition, text.TrimEnd('\r'));
    }

    public void Format(string marker)
    {
        if (!IsEnabled || IsReadOnly) return;
        Edit(() =>
        {
            var selection = Document.Selection;
            if (marker == "**") selection.CharacterFormat.Bold = FormatEffect.Toggle;
            else if (marker == "_") selection.CharacterFormat.Italic = FormatEffect.Toggle;
            else if (marker == "# ") ToggleHeading();
            else ToggleList(marker == "- " ? Bullet : OpenBox);
        });
        Focus(FocusState.Programmatic);
    }

    private void ToggleHeading()
    {
        var range = Document.Selection.GetClone();
        range.Expand(TextRangeUnit.Paragraph);
        var heading = HeadingAt(range.StartPosition) == 0;
        if (heading)
        {
            range.CharacterFormat.Size = HeadingSize(1);
            range.CharacterFormat.Weight = WeightOf(1);
        }
        else ClearHeading(range);
        StyleParagraph(range.StartPosition, heading);
    }

    private void ClearHeading(ITextRange paragraph)
    {
        paragraph.CharacterFormat.Size = BodySize;
        paragraph.CharacterFormat.Weight = Document.GetDefaultCharacterFormat().Weight;
    }

    private void ToggleList(string marker)
    {
        var selection = Document.Selection;
        var range = selection.GetClone();
        range.Expand(TextRangeUnit.Paragraph);
        range.GetText(TextGetOptions.None, out var text);
        var lines = text.Split('\r');
        if (lines.Length > 1 && lines[^1].Length == 0) lines = lines[..^1];
        var items = lines.Select(line => ListItem().Match(line)).ToArray();
        var remove = items.All(item => item.Success && (item.Groups["marker"].Value == marker || marker == OpenBox && item.Groups["marker"].Value == TickedBox));
        var starts = new int[lines.Length];
        for (var index = 1; index < lines.Length; index++) starts[index] = starts[index - 1] + lines[index - 1].Length + 1;
        var single = lines.Length == 1 ? Math.Max(selection.EndPosition - range.StartPosition, 0) : -1;
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            var start = range.StartPosition + starts[index];
            var at = start + (items[index].Success ? items[index].Groups["indent"].Length : 0);
            var old = items[index].Success ? items[index].Groups["marker"].Length : 0;
            if (HeadingAt(start) > 0) ClearHeading(Document.GetRange(start, start + lines[index].Length));
            // Replace only markers, so bold, links and other body formatting survive.
            Replace(at, old, remove ? "" : marker);
            StyleParagraph(start, false);
            if (single >= 0)
            {
                var caret = Math.Max(at + (remove ? 0 : marker.Length), start + single + (remove ? 0 : marker.Length) - old);
                selection.SetRange(caret, caret);
            }
        }
    }

    private void Replace(int start, int length, string text)
    {
        var range = Document.GetRange(start, start + length);
        range.SetText(TextSetOptions.None, text);
        if (text.Length > 0) range.CharacterFormat.SetClone(Document.GetDefaultCharacterFormat());
    }

    private void PromoteTypedMarkdown()
    {
        var selection = Document.Selection;
        if (selection.StartPosition != selection.EndPosition) return;
        var (start, raw) = ParagraphAt(selection.StartPosition);
        var inline = TypedEmphasis().Matches(raw).Cast<Match>().Reverse().ToList();
        var item = TypedListItem().Match(raw);
        var level = MeetingNotesRichText.ParseLine(raw).Heading;
        if (inline.Count == 0 && !item.Success && level == 0) return;
        var caret = selection.StartPosition;
        _applying = true;
        Document.BeginUndoGroup();
        try
        {
            foreach (var match in inline)
            {
                var marker = match.Groups["marker"].Value;
                var body = Document.GetRange(start + match.Groups["body"].Index, start + match.Groups["body"].Index + match.Groups["body"].Length);
                if (marker == "`") body.CharacterFormat.Name = CodeFont;
                else if (marker.Length == 2) body.CharacterFormat.Bold = FormatEffect.On;
                else body.CharacterFormat.Italic = FormatEffect.On;
                var trailing = start + match.Index + match.Length - marker.Length;
                Document.GetRange(trailing, trailing + marker.Length).SetText(TextSetOptions.None, "");
                Document.GetRange(start + match.Index, start + match.Index + marker.Length).SetText(TextSetOptions.None, "");
                if (caret >= trailing + marker.Length) caret -= marker.Length;
                if (caret >= start + match.Index + marker.Length) caret -= marker.Length;
            }
            if (level > 0)
            {
                var length = level + 1;
                Document.GetRange(start, start + length).SetText(TextSetOptions.None, "");
                var paragraph = Document.GetRange(start, start);
                paragraph.Expand(TextRangeUnit.Paragraph);
                paragraph.CharacterFormat.Size = HeadingSize(level);
                paragraph.CharacterFormat.Weight = WeightOf(level);
                StyleParagraph(start, true);
                caret = Math.Max(start, caret - length);
            }
            else if (item.Success)
            {
                var typed = item.Groups["marker"];
                var marker = !item.Groups["box"].Success ? Bullet : item.Groups["box"].Value == " " ? OpenBox : TickedBox;
                Replace(start + typed.Index, typed.Length, marker);
                StyleParagraph(start, false);
                caret = Math.Max(start, caret + marker.Length - typed.Length);
            }
            selection.SetRange(caret, caret);
        }
        finally { Document.EndUndoGroup(); _applying = false; }
    }

    private void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        if (IsReadOnly || !IsEnabled) return;
        var control = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (control && args.Key is VirtualKey.Z or VirtualKey.Y) _undoing = control;
        else _undoing = false;
        if (args.Key != VirtualKey.Enter) return;
        if (control) args.Handled = ToggleBox(Document.Selection.StartPosition);
        else args.Handled = ContinueList() || LeaveHeading();
    }

    private bool LeaveHeading()
    {
        var selection = Document.Selection;
        var (start, text) = ParagraphAt(selection.StartPosition);
        if (text.Length == 0 || selection.StartPosition != selection.EndPosition || selection.EndPosition != start + text.Length || HeadingAt(start) == 0) return false;
        Edit(() =>
        {
            var next = selection.EndPosition + 1;
            selection.SetText(TextSetOptions.None, "\r");
            selection.SetRange(next, next);
            selection.CharacterFormat.SetClone(Document.GetDefaultCharacterFormat());
            StyleParagraph(next, false);
        });
        return true;
    }

    private bool ContinueList()
    {
        var selection = Document.Selection;
        var (start, text) = ParagraphAt(selection.StartPosition);
        var item = ListItem().Match(text);
        if (!item.Success || selection.StartPosition < start + item.Length) return false;
        Edit(() =>
        {
            if (text.Length == item.Length)
            {
                Document.GetRange(start, start + item.Length).SetText(TextSetOptions.None, "");
                selection.SetRange(start, start);
                StyleParagraph(start, false);
                return;
            }
            var marker = item.Groups["marker"].Value;
            if (marker == TickedBox) marker = OpenBox;
            else if (item.Groups["number"].Success && int.TryParse(item.Groups["number"].Value, out var number))
                marker = $"{number + 1}{marker[item.Groups["number"].Length..]}";
            var next = selection.StartPosition + 1;
            var prefix = item.Groups["indent"].Value + marker;
            selection.SetText(TextSetOptions.None, "\r" + prefix);
            Document.GetRange(next, next + prefix.Length).CharacterFormat.SetClone(Document.GetDefaultCharacterFormat());
            StyleParagraph(next, false);
            selection.SetRange(next + prefix.Length, next + prefix.Length);
            selection.CharacterFormat.SetClone(Document.GetDefaultCharacterFormat());
        });
        return true;
    }

    private void TickTappedBox(object sender, TappedRoutedEventArgs args)
    {
        var selection = Document.Selection;
        if (IsReadOnly || !IsEnabled || selection.StartPosition != selection.EndPosition) return;
        var (start, text) = ParagraphAt(selection.StartPosition);
        var item = ListItem().Match(text);
        if (item.Success && selection.StartPosition - start <= item.Groups["marker"].Index + 1) args.Handled = ToggleBox(selection.StartPosition);
    }

    private bool ToggleBox(int position)
    {
        var (start, text) = ParagraphAt(position);
        var marker = ListItem().Match(text).Groups["marker"];
        if (marker.Value is not (OpenBox or TickedBox)) return false;
        Edit(() =>
        {
            Replace(start + marker.Index, marker.Length, marker.Value == OpenBox ? TickedBox : OpenBox);
            StyleParagraph(start, false);
            var caret = Math.Max(position, start + marker.Index + marker.Length);
            Document.Selection.SetRange(caret, caret);
        });
        return true;
    }

    private async void PasteMarkdown(object sender, TextControlPasteEventArgs args)
    {
        args.Handled = true;
        try
        {
            var content = Clipboard.GetContent();
            if (IsReadOnly || !content.Contains(StandardDataFormats.Text)) return;
            var lines = Parse(await content.GetTextAsync());
            Edit(() =>
            {
                var selection = Document.Selection;
                var start = selection.StartPosition;
                var text = TextOf(lines);
                selection.SetText(TextSetOptions.None, text);
                Style(start, lines);
                selection.SetRange(start + text.Length, start + text.Length);
            });
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<marker>• |☐ |☑ |(?<number>\d{1,9})[.)] )")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^[ \t]*(?<marker>[-*+•] \[(?<box>[ xX])\] |[-*+] )")]
    private static partial Regex TypedListItem();

    [GeneratedRegex(@"(?<!\\)(?<marker>\*\*|__|`|(?<!\*)\*(?!\*)|(?<!\w)_(?!_))(?=\S)(?<body>.+?)(?<=\S)(?<!\\)\k<marker>", RegexOptions.None, 100)]
    private static partial Regex TypedEmphasis();
}
