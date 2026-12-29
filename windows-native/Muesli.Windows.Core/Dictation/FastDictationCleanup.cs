using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

/// <summary>Conservative formatting for local dictation when model cleanup is off.</summary>
internal static partial class FastDictationCleanup
{
    // Anchor at the first space to keep a long whitespace run linear. Do not join ".NET",
    // file extensions, command flags or other punctuation attached to the next word.
    [GeneratedRegex(@"(?<!\s)[ \t]+(?=[,.;:!?](?:\s|$))", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceBeforePunctuation();

    public static string Apply(string text)
    {
        text = SpaceBeforePunctuation().Replace(text, "");
        char[]? updated = null;
        var sentenceStart = true;
        for (var index = 0; index < text.Length;)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            var start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index])) index++;
            var token = text.AsSpan(start, index - start).TrimStart("\"'“‘([{");
            if (token.IsEmpty) continue;
            var end = token.TrimEnd("\"'”’)]}");
            var word = end.TrimEnd(".,;:!?");

            // Only change a plain word. Internal capitals, digits, underscores, URLs, email
            // addresses, versions and file names often carry meaningful case.
            if (!word.IsEmpty && (IsPronoun(word) || (sentenceStart && IsPlainWord(word))))
            {
                updated ??= text.ToCharArray();
                updated[index - token.Length] = char.ToUpperInvariant(word[0]);
            }

            sentenceStart = end.EndsWith('!') || end.EndsWith('?') ||
                (end.EndsWith('.') && !end.EndsWith("..") && !IsAbbreviation(word));
        }

        return updated is null ? text : new string(updated);
    }

    private static bool IsPronoun(ReadOnlySpan<char> word) =>
        word is "i" or "i'm" or "i'll" or "i'd" or "i've" or "i’m" or "i’ll" or "i’d" or "i’ve";

    private static bool IsPlainWord(ReadOnlySpan<char> word)
    {
        if (!char.IsAsciiLetterLower(word[0])) return false;
        foreach (var c in word)
        {
            if (!char.IsAsciiLetterLower(c) && c is not ('\'' or '’')) return false;
        }
        return true;
    }

    private static bool IsAbbreviation(ReadOnlySpan<char> word) =>
        (word.Length == 1 && char.IsAsciiLetterUpper(word[0])) ||
        word.Contains('.') ||
        word.Equals("mr", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("mrs", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("ms", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("dr", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("prof", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("vs", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("etc", StringComparison.OrdinalIgnoreCase);
}
