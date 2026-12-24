using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed partial class MeetingChatAnswerStream(Func<string, Task>? receiver, TimeProvider? time = null)
{
    private const int MaximumBytes = 64_000;
    private const int UnicodeEscapeLength = 6;
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(80);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly StringBuilder _raw = new();
    private int _bytes;
    private long? _lastEmission;
    private string _emitted = "";
    private bool _oversized;

    public async Task AppendAsync(string delta)
    {
        if (receiver is null || _oversized) return;
        _bytes += Encoding.UTF8.GetByteCount(delta);
        if (_bytes > MaximumBytes)
        {
            _oversized = true;
            await receiver("");
            return;
        }
        _raw.Append(delta);
        if (_lastEmission is { } last && _time.GetElapsedTime(last) < MinimumInterval) return;
        _lastEmission = _time.GetTimestamp();
        await FlushAsync();
    }

    public async Task FlushAsync()
    {
        if (receiver is null || _oversized || Markdown(_raw.ToString()) is not { Length: > 0 } text || text == _emitted) return;
        _emitted = text;
        await receiver(text);
    }

    public static string? Markdown(string raw)
    {
        if (AnswerHeader().Match(raw) is not { Success: true } header) return null;
        var body = raw.AsSpan(header.Length);
        var end = CompleteLiteralLength(body);
        if (end < 0) return null;
        try { return JsonSerializer.Deserialize<string>($"\"{body[..end]}\""); }
        catch (JsonException) { return null; }
    }

    private static int CompleteLiteralLength(ReadOnlySpan<char> body)
    {
        var end = 0;
        while (end < body.Length && body[end] != '"')
        {
            if (body[end] != '\\') { end++; continue; }
            if (end + 1 >= body.Length) break;
            if (body[end + 1] != 'u') { end += 2; continue; }
            if (end + UnicodeEscapeLength > body.Length) break;
            if (!ushort.TryParse(body.Slice(end + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var unit)) return -1;
            var length = char.IsHighSurrogate((char)unit) ? UnicodeEscapeLength * 2 : UnicodeEscapeLength;
            if (end + length > body.Length) break;
            end += length;
        }
        return end > 0 && char.IsHighSurrogate(body[end - 1]) ? end - 1 : end;
    }

    [GeneratedRegex("""^\s*\{\s*(?:"status"\s*:\s*"(?:answered|conversation|insufficient_evidence)"\s*,\s*)?"markdown"\s*:\s*\x22""")]
    private static partial Regex AnswerHeader();
}
