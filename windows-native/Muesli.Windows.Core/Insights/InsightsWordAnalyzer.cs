using System.Text.RegularExpressions;

namespace Muesli.Windows.Core.Insights;

public sealed record InsightWordCount(string Word, int Count);

public enum InsightsRange
{
    ThirtyDays,
    NinetyDays,
    TwelveMonths,
    AllTime
}

public sealed record InsightsTotals(
    int DictationWords,
    int DictationSessions,
    int MeetingWords,
    int Meetings,
    double AverageWpm)
{
    public int TotalWords => DictationWords + MeetingWords;
}

/// <summary>One row of the macOS "Your dictation habits" ranking; <c>Id</c> "unknown" collects sessions with nothing recorded.</summary>
public sealed record InsightsUsage(string Id, string Name, int Sessions, int Words)
{
    public const string UnknownId = "unknown";
}

public sealed record InsightsDailyActivity(DateTime Date, int Words, int Meetings, double Intensity);

public sealed record InsightsSnapshot(
    InsightsRange Range,
    DateTime GeneratedAt,
    InsightsTotals Lifetime,
    InsightsTotals Selected,
    IReadOnlyList<InsightsDailyActivity> DailyActivity,
    int CurrentStreakDays,
    int LongestStreakDays,
    int ActiveDaysInRange,
    IReadOnlyList<InsightWordCount> DictationWords,
    IReadOnlyList<InsightWordCount> MeetingWords);

public static partial class InsightsWordAnalyzer
{
    public const int WordCloudSize = 32;
    private const int LanguageSampleSize = 400;

    private static readonly IReadOnlyList<HashSet<string>> StopWords = new[]
    {
        "a about actually all also an and are as at basically be been but by can could did do does even for from get go gonna got had has have he her here hers him his hmm how i if in into is it its just kind let like literally me more my no not of okay on one or other our ours really right she should so some sort still than that the their them then there these they this to too uh um up us very wanna want was we well were what when where which who why will with would yeah yes you your yours i'm i've i'll i'd it's that's there's we're we've we'll you're you've they're don't doesn't didn't can't couldn't isn't wasn't aren't won't wouldn't shouldn't",
        "a al algo como con de del el ella en es esta este la las lo los más no o para pero por que se sin su sus un una y ya",
        "à au aux avec ce ces dans de des du elle en est et il je la le les mais ne nous on ou pas pour que qui se sur tu un une vous",
        "aber als am an auch auf aus bei das der die ein eine er es für hat ich im in ist mit nicht oder sie sind und von war was wir zu",
        "a al che con da del della di e è gli ha i il in la le lo ma non o per più se sono su un una",
        "a as com como da das de do dos e é em essa este eu foi mais mas na não no o os ou para por que se um uma",
        "और का की के को है हैं था थी में से पर यह वह एक नहीं भी तो"
    }.Select(words => words.Split(' ').ToHashSet(StringComparer.OrdinalIgnoreCase)).ToList();

    public static IReadOnlyList<InsightWordCount> TopWords(IEnumerable<string> texts, int take = WordCloudSize)
    {
        return texts.AsParallel()
            .Aggregate(
                () => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                Accumulate,
                Combine,
                counts => counts)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(take)
            .Select(pair => new InsightWordCount(pair.Key.ToLowerInvariant(), pair.Value))
            .ToList();
    }

    public static InsightsSnapshot Build(
        IEnumerable<(DateTime Timestamp, string Text, int DurationMs)> dictations,
        IEnumerable<(DateTime CreatedAt, string Transcript)> meetings,
        InsightsRange range,
        DateTime now) => new InsightsLibrary(dictations, meetings).Snapshot(range, now);

    /// <summary>
    /// Dictation sessions and words in the range grouped by <c>Key</c> (a model or an app), most
    /// sessions first. A missing key counts toward the "unknown" row.
    /// </summary>
    public static IReadOnlyList<InsightsUsage> Usage(
        IEnumerable<(DateTime Timestamp, string Text, string? Key, string? Name)> dictations,
        InsightsRange range,
        DateTime now)
    {
        var start = StartDate(range, now.Date);
        return dictations
            .Where(item => start is null || item.Timestamp.Date >= start)
            .GroupBy(item => string.IsNullOrWhiteSpace(item.Key) ? InsightsUsage.UnknownId : item.Key!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new InsightsUsage(
                group.Key,
                group.Select(item => item.Name).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? group.Key,
                group.Count(),
                group.Sum(item => CountWords(item.Text))))
            .OrderByDescending(usage => usage.Sessions)
            .ThenByDescending(usage => usage.Words)
            .ToList();
    }

    public static string RangeLabel(InsightsRange range) => range switch
    {
        InsightsRange.ThirtyDays => "Last 30 days",
        InsightsRange.NinetyDays => "Last 90 days",
        InsightsRange.TwelveMonths => "Last 12 months",
        _ => "All time"
    };

    public static InsightsRange ParseRange(string? label) => label switch
    {
        "Last 30 days" => InsightsRange.ThirtyDays,
        "Last 90 days" => InsightsRange.NinetyDays,
        "Last 12 months" => InsightsRange.TwelveMonths,
        _ => InsightsRange.AllTime
    };

    public static DateTime? StartDate(InsightsRange range, DateTime today) => range switch
    {
        InsightsRange.ThirtyDays => today.AddDays(-29),
        InsightsRange.NinetyDays => today.AddDays(-89),
        InsightsRange.TwelveMonths => today.AddYears(-1),
        _ => null
    };

    public static string CleanMeetingTranscript(string? transcript)
    {
        var text = TimestampedSpeaker().Replace(transcript ?? "", "");
        text = SpeakerLabel().Replace(text, "");
        return SoundLabel().Replace(text, " ");
    }

    private static Dictionary<string, int> Accumulate(Dictionary<string, int> counts, string? text)
    {
        if (string.IsNullOrEmpty(text)) return counts;
        var words = new List<string>();
        foreach (var match in Word().EnumerateMatches(text))
        {
            words.Add(text.Substring(match.Index, match.Length).Replace('\u2019', '\''));
        }

        var sample = words.Take(LanguageSampleSize).ToList();
        var ignored = StopWords.MaxBy(stopWords => sample.Count(stopWords.Contains))!;
        foreach (var word in words.Where(word => word.Length > 1 && !word.Any(char.IsDigit) && !ignored.Contains(word)))
        {
            counts[word] = counts.GetValueOrDefault(word) + 1;
        }

        return counts;
    }

    private static Dictionary<string, int> Combine(Dictionary<string, int> total, Dictionary<string, int> part)
    {
        foreach (var (word, count) in part) total[word] = total.GetValueOrDefault(word) + count;
        return total;
    }

    private static int CountWords(string text) => LibraryMetrics.CountWords(text);

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+(?:['\u2019][\p{L}\p{M}]+)*")]
    private static partial Regex Word();

    [GeneratedRegex(@"^[^\S\r\n]*\[[0-9]{2}:[0-9]{2}(?::[0-9]{2})?\]\s+[^:\r\n]+:\s*", RegexOptions.Multiline)]
    private static partial Regex TimestampedSpeaker();

    [GeneratedRegex(
        @"^[^\S\r\n]*(?:\[[^\]\r\n]+\]\s*)?(?:speaker\s*[0-9]+|local\s+speaker(?:\s+[0-9]+)?|multiple\s+speakers|unknown\s+speaker|you|others)\s*:\s*",
        RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex SpeakerLabel();

    [GeneratedRegex(@"\[(?:blank_audio|music playing|audience laughing|applause|laughter|inaudible|silence)[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex SoundLabel();
}
