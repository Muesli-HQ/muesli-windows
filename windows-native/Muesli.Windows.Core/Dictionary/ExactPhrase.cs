namespace Muesli.Windows.Services;

/// <summary>
/// A shortcut trigger or an alias, matched as whole words exactly as written: only letter case, the
/// amount of white space and the shape of an apostrophe may differ. As on macOS, sentence punctuation
/// and quotes may surround it, but nothing may be attached to it, so "my signature" does not match
/// "my signatures", "my signature's" or "my signature-style".
/// </summary>
internal sealed class ExactPhrase
{
    private const string AttachedPunctuation = ".,!?;:\"'()[]{}“”‘’«»‹›„¿¡";
    private const string SeparatingPunctuation = "—–…。，、！？；：「」『』（）【】《》";

    private readonly string[] _words;

    private ExactPhrase(string[] words, int firstWordOffset)
    {
        _words = words;
        FirstWordOffset = firstWordOffset;
    }

    /// <summary>How many characters come before the first letter or digit, as in ".net".</summary>
    public int FirstWordOffset { get; }

    /// <summary>Null when the phrase does not begin with something that can be spoken.</summary>
    public static ExactPhrase? Create(string? phrase)
    {
        var words = Words(phrase);
        if (words.Length == 0) return null;
        var first = DictionaryCorrectionService.FirstWord(words[0]);
        return first.Success ? new ExactPhrase(words, first.Index) : null;
    }

    /// <summary>Phrases with the same key are one phrase to this matcher.</summary>
    public static string Key(string? phrase) =>
        string.Join(' ', Words(phrase).Select(word => string.Concat(word.Select(Fold))));

    public bool TryMatch(string text, int start, out int end)
    {
        end = start;
        if (start < 0 || !IsBoundary(text, start - 1, -1)) return false;
        for (var index = 0; index < _words.Length; index++)
        {
            if (index > 0)
            {
                var gap = end;
                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
                if (end == gap) return false;
            }

            var word = _words[index];
            if (end + word.Length > text.Length) return false;
            for (var offset = 0; offset < word.Length; offset++)
                if (Fold(text[end + offset]) != Fold(word[offset])) return false;
            end += word.Length;
        }

        return IsBoundary(text, end, 1);
    }

    private static bool IsBoundary(string text, int index, int step)
    {
        for (; index >= 0 && index < text.Length; index += step)
        {
            if (char.IsWhiteSpace(text[index]) || SeparatingPunctuation.Contains(text[index])) return true;
            if (!AttachedPunctuation.Contains(text[index])) return false;
        }

        return true;
    }

    private static string[] Words(string? phrase) =>
        (phrase ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static char Fold(char character) => character is '’' or 'ʼ' ? '\'' : char.ToUpperInvariant(character);
}
