using System.Text;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services.Chat;

/// <summary>macOS AIMarkdownBlock (AIElementsSwift, e4a58e1): the blocks an answer is drawn from. No HTML
/// is run and nothing external is loaded.</summary>
public abstract record ChatMarkdownBlock
{
    /// <summary>One line of text; blank lines are kept as spacing.</summary>
    public sealed record Line(string Text) : ChatMarkdownBlock;

    public sealed record Quote(string Text) : ChatMarkdownBlock;

    public sealed record Code(string Text) : ChatMarkdownBlock;

    /// <summary>The first row is the header. Every row has the same number of cells.</summary>
    public sealed record Table(IReadOnlyList<IReadOnlyList<string>> Rows) : ChatMarkdownBlock;
}

public static partial class ChatMarkdown
{
    public static IReadOnlyList<ChatMarkdownBlock> Parse(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', '\r');
        var blocks = new List<ChatMarkdownBlock>();
        for (var index = 0; index < lines.Length;)
        {
            if (OpeningFence(lines[index]) is { } fence)
            {
                index++;
                var code = new List<string>();
                while (index < lines.Length && !ClosesFence(lines[index], fence.Character, fence.Length)) code.Add(lines[index++]);
                blocks.Add(new ChatMarkdownBlock.Code(string.Join('\n', code)));
                if (index < lines.Length) index++;
            }
            else if (TableAt(lines, index) is { } rows)
            {
                blocks.Add(new ChatMarkdownBlock.Table(rows));
                index += rows.Count + 1;
            }
            else if (QuotedText(lines[index]) is not null)
            {
                var quote = new List<string>();
                while (index < lines.Length && QuotedText(lines[index]) is { } text) { quote.Add(text); index++; }
                blocks.Add(new ChatMarkdownBlock.Quote(string.Join('\n', quote)));
            }
            else blocks.Add(new ChatMarkdownBlock.Line(lines[index++]));
        }
        return blocks;
    }

    /// <summary>
    /// One line's text runs, its list depth and its list marker. A name such as my_file_name stays as written: an underscore
    /// inside a word is not emphasis.
    /// </summary>
    public static (MeetingNoteLine Line, int Indent, string Marker) ParseLine(string text)
    {
        var trimmed = text.TrimStart(' ', '\t');
        var spaces = text[..^trimmed.Length].Sum(character => character == '\t' ? 4 : 1);
        var marker = ListMarker().Match(trimmed).Value;
        trimmed = trimmed[marker.Length..];
        // Odd segments are inline code, where a backslash would be shown.
        var segments = trimmed.Split('`');
        for (var index = 0; index < segments.Length; index += 2) segments[index] = WordUnderscore().Replace(segments[index], @"\_");
        var content = string.Join('`', segments);
        return (marker.Length == 0 ? MeetingNotesRichText.ParseLine(content) : new MeetingNoteLine(0, MeetingNotesRichText.ParseInline(content)),
            Math.Min(spaces / 2, 4), ShownMarker(marker.Trim()));
    }

    private static string ShownMarker(string marker) => marker switch
    {
        "-" or "*" or "+" => "•",
        [_, ' ', '[', ' ', ']'] => "☐",
        [_, ' ', '[', _, ']'] => "☑",
        _ => marker
    };

    private static string? QuotedText(string line)
    {
        var text = line.Trim();
        return text == ">" ? "" : text.StartsWith("> ", StringComparison.Ordinal) ? text[2..] : null;
    }

    private static (char Character, int Length)? OpeningFence(string line)
    {
        var text = line.Trim();
        if (text.Length < 3 || text[0] is not ('`' or '~')) return null;
        var length = text.TakeWhile(character => character == text[0]).Count();
        return length < 3 ? null : (text[0], length);
    }

    private static bool ClosesFence(string line, char character, int length)
    {
        var text = line.Trim();
        return text.Length >= length && text.All(item => item == character);
    }

    private static List<IReadOnlyList<string>>? TableAt(string[] lines, int index)
    {
        if (index + 1 >= lines.Length || Cells(lines[index]) is not { } header || Cells(lines[index + 1]) is not { } separators
            || header.Count != separators.Count || separators.Any(cell => !Separator().IsMatch(cell))) return null;
        var rows = new List<IReadOnlyList<string>> { header };
        for (var next = index + 2; next < lines.Length && Cells(lines[next]) is { } cells && cells.Count == header.Count; next++) rows.Add(cells);
        return rows;
    }

    /// <summary>The cells of a row, or null when the line has no "|" outside inline code.</summary>
    private static List<string>? Cells(string line)
    {
        var text = line.Trim();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var fence = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\\' && index + 1 < text.Length)
            {
                var next = text[++index];
                if (next != '|') cell.Append('\\');
                cell.Append(next);
            }
            else if (character == '`')
            {
                var count = 1;
                while (index + count < text.Length && text[index + count] == '`') count++;
                if (fence == count) fence = 0; else if (fence == 0) fence = count;
                cell.Append('`', count);
                index += count - 1;
            }
            else if (character == '|' && fence == 0) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
            else cell.Append(character);
        }
        if (cells.Count == 0) return null;
        cells.Add(cell.ToString().Trim());
        if (text.StartsWith('|') && cells[0].Length == 0) cells.RemoveAt(0);
        if (text.EndsWith('|') && cells.Count > 1 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    [GeneratedRegex(@"(?<=\w)_(?=\w)")] private static partial Regex WordUnderscore();
    [GeneratedRegex(@"^(?:[-*+] (?:\[[ xX]\] )?|\d+[.)]\s+)")] private static partial Regex ListMarker();
    [GeneratedRegex("^:?-{3,}:?$")] private static partial Regex Separator();
}
