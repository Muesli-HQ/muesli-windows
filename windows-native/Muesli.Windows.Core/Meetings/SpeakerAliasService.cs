using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public static class SpeakerAliasService
{
    public static IReadOnlySet<string> KnownLabels(IReadOnlyDictionary<string, string> aliases) =>
        aliases.Keys.Concat(aliases.Values)
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label.Trim())
            .ToHashSet(StringComparer.Ordinal);

    public static string Apply(string text, IReadOnlyDictionary<string, string> aliases) =>
        string.IsNullOrWhiteSpace(text) || aliases.Count == 0
            ? text
            : SpeakerTranscript.Relabel(text, aliases, KnownLabels(aliases));

    public static string ApplyToNotes(string notes, IReadOnlyDictionary<string, string> aliases)
    {
        if (string.IsNullOrWhiteSpace(notes)) return notes;
        foreach (var alias in aliases.OrderByDescending(alias => alias.Key.Length))
        {
            if (string.IsNullOrWhiteSpace(alias.Value) || !SpeakerTranscript.IsNumberedLabel(alias.Key)) continue;
            notes = Regex.Replace(notes, $@"(?<!\w){Regex.Escape(alias.Key)}(?!\w)", _ => alias.Value.Trim());
        }
        return notes;
    }

    public static string Restore(string edited, string original, IReadOnlyDictionary<string, string> aliases)
    {
        if (string.IsNullOrWhiteSpace(edited) || aliases.Count == 0) return edited;
        var known = KnownLabels(aliases);
        var renamed = aliases
            .Where(alias => !string.IsNullOrWhiteSpace(alias.Value) && alias.Key != alias.Value)
            .ToLookup(alias => alias.Value.Trim(), alias => alias.Key, StringComparer.Ordinal);
        var untouched = TextLines.Split(original)
            .GroupBy(line => Apply(line.Text, aliases), line => line.Text, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<string>(group), StringComparer.Ordinal);
        var spoken = SpeakerTranscript.Labels(original, known).ToHashSet(StringComparer.Ordinal);
        return SpeakerTranscript.RewriteLines(edited, line =>
        {
            if (untouched.TryGetValue(line, out var originals) && originals.Count > 0) return originals.Dequeue();
            if (SpeakerTranscript.ParseLine(line, known) is not { } parsed || !renamed.Contains(parsed.Label)) return line;
            var sources = renamed[parsed.Label];
            return parsed.Prefix + (sources.FirstOrDefault(spoken.Contains) ?? sources.First()) + parsed.Suffix;
        });
    }
}
