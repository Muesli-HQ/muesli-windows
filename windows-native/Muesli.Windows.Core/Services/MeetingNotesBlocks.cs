using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public enum MeetingNotesBlockKind
{
    Blank,
    Heading,
    Text,
    Bullet,
    Checklist,
    Numbered,
    Quote,
    Rule,
    Code,
    Table
}

public sealed record MeetingNotesBlock(MeetingNotesBlockKind Kind, int Line, int LineCount = 1)
{
    public int Level { get; init; }
    public int Indent { get; init; }
    public string Marker { get; init; } = "";
    public bool IsChecked { get; init; }
    public string Text { get; init; } = "";
    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = [];

    public bool Covers(int line) => line >= Line && line < Line + LineCount;
}

public static partial class MeetingNotesBlocks
{
    private const int MaxIndent = 4;
    private const int SpacesPerIndent = 2;
    private const int SpacesPerTab = 4;

    public static IReadOnlyList<MeetingNotesBlock> Parse(string markdown)
    {
        var lines = TextLines.Split(markdown).Select(line => line.Text).ToArray();
        var blocks = new List<MeetingNotesBlock>();
        for (var index = 0; index < lines.Length;)
        {
            var block = CodeAt(lines, index) ?? TableAt(lines, index) ?? LineAt(lines[index], index);
            blocks.Add(block);
            index += block.LineCount;
        }
        return blocks;
    }

    public static int IndentOf(string line) =>
        Math.Min(line.TakeWhile(char.IsWhiteSpace).Sum(character => character == '\t' ? SpacesPerTab : 1) / SpacesPerIndent, MaxIndent);

    public static string SetChecked(string markdown, int line, bool isChecked)
    {
        var target = TextLines.Split(markdown).Skip(line).FirstOrDefault();
        if (target.Text is null || ChecklistItem().Match(target.Text) is not { Success: true } item) return markdown;
        var mark = target.Start + item.Groups["mark"].Index;
        return string.Concat(markdown.AsSpan(0, mark), isChecked ? "x" : " ", markdown.AsSpan(mark + 1));
    }

    public static string CarryChecks(string previous, string next)
    {
        var done = Parse(previous)
            .Where(block => block is { Kind: MeetingNotesBlockKind.Checklist, IsChecked: true })
            .Select(ItemKey)
            .ToList();
        foreach (var item in Parse(next).Where(block => block is { Kind: MeetingNotesBlockKind.Checklist, IsChecked: false }))
            if (done.Remove(ItemKey(item))) next = SetChecked(next, item.Line, true);
        return next;
    }

    public static int LineOf(string markdown, int offset) =>
        TextLines.Split(markdown).TakeWhile(line => line.End + line.Break.Length <= offset && line.Break.Length > 0).Count();

    private static string ItemKey(MeetingNotesBlock item) =>
        string.Concat(item.Text.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static MeetingNotesBlock LineAt(string source, int index)
    {
        var line = source.Trim();
        if (line.Length == 0) return new(MeetingNotesBlockKind.Blank, index);
        if (Heading().Match(line) is { Success: true } heading)
            return new(MeetingNotesBlockKind.Heading, index) { Level = heading.Groups[1].Length, Text = heading.Groups[2].Value };
        if (Rule().IsMatch(line)) return new(MeetingNotesBlockKind.Rule, index);

        var indent = IndentOf(source);
        if (ChecklistItem().Match(line) is { Success: true } item)
            return new(MeetingNotesBlockKind.Checklist, index)
            {
                Indent = indent, IsChecked = item.Groups["mark"].Value != " ", Text = line[item.Length..].Trim()
            };
        if (BulletItem().Match(line) is { Success: true } bullet)
            return new(MeetingNotesBlockKind.Bullet, index) { Indent = indent, Text = line[bullet.Length..] };
        if (NumberedItem().Match(line) is { Success: true } numbered)
            return new(MeetingNotesBlockKind.Numbered, index) { Indent = indent, Marker = numbered.Groups[1].Value, Text = numbered.Groups[2].Value };
        if (Quote().Match(line) is { Success: true } quote)
            return new(MeetingNotesBlockKind.Quote, index) { Text = quote.Groups[1].Value };
        return new(MeetingNotesBlockKind.Text, index) { Text = line };
    }

    private static MeetingNotesBlock? CodeAt(string[] lines, int start)
    {
        if (Fence().Match(lines[start]) is not { Success: true } open) return null;
        var marker = open.Groups[1].Value;
        for (var end = start + 1; end < lines.Length; end++)
        {
            if (Fence().Match(lines[end]) is not { Success: true } close || close.Groups[2].Length > 0
                || close.Groups[1].Value[0] != marker[0] || close.Groups[1].Length < marker.Length) continue;
            return new(MeetingNotesBlockKind.Code, start, end - start + 1) { Text = string.Join('\n', lines[(start + 1)..end]) };
        }
        return null;
    }

    private static MeetingNotesBlock? TableAt(string[] lines, int start)
    {
        if (start + 1 >= lines.Length || !lines[start].Contains('|') || !TableDivider().IsMatch(lines[start + 1])) return null;
        var header = Cells(lines[start]);
        if (Cells(lines[start + 1]).Count != header.Count) return null;
        var rows = new List<IReadOnlyList<string>> { header };
        var end = start + 2;
        for (; end < lines.Length && lines[end].Contains('|') && lines[end].Trim().Length > 0; end++)
            rows.Add(Cells(lines[end]).Concat(Enumerable.Repeat("", header.Count)).Take(header.Count).ToList());
        return new(MeetingNotesBlockKind.Table, start, end - start) { Rows = rows };
    }

    private static List<string> Cells(string line)
    {
        var row = line.Trim();
        if (row.StartsWith('|')) row = row[1..];
        if (row.EndsWith('|') && !row.EndsWith(@"\|", StringComparison.Ordinal)) row = row[..^1];
        return CellBreak().Split(row).Select(cell => cell.Trim().Replace(@"\|", "|")).ToList();
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(?:-{3,}|\*{3,}|_{3,})$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^\s*[-*+]\s+\[(?<mark>[ xX])\](?=\s)")]
    private static partial Regex ChecklistItem();

    [GeneratedRegex(@"^[-*+•]\s+(?=\S)")]
    private static partial Regex BulletItem();

    [GeneratedRegex(@"^(\d{1,9}[.)])\s+(\S.*)$")]
    private static partial Regex NumberedItem();

    [GeneratedRegex(@"^>\s?(.*)$")]
    private static partial Regex Quote();

    [GeneratedRegex(@"^\s*(`{3,}|~{3,})\s*(\S*)")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)*\|?\s*$")]
    private static partial Regex TableDivider();

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex CellBreak();
}
