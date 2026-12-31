using System.Globalization;

namespace Muesli.Windows.Services;

public readonly record struct ContributionTotals(long Words, long Meetings);

public enum ContributionAction { GitHub, Coffee, Tweet, LinkedIn }
public enum MilestoneKind { Words, Meetings }

// Only these six values persist. In particular, closing the dashboard is not a new app launch.
public sealed record ContributionProgress(
    long? NextWords = null, long? NextMeetings = null,
    bool GitHub = false, bool Coffee = false, bool Tweet = false, bool LinkedIn = false);

public sealed record ContributionPrompt(MilestoneKind Kind, long Count, IReadOnlyList<ContributionAction> Actions)
{
    public string Title => Kind == MilestoneKind.Words
        ? $"You crossed {ContributionLinks.Format(Count)} words!"
        : $"You captured {ContributionLinks.Format(Count)} meetings!";

    public string Message => Kind == MilestoneKind.Meetings
        ? "That is a lot of conversations turned into something useful. If muesli has been keeping your meetings in order, a GitHub star or a coffee helps keep it moving."
        : Actions.Contains(ContributionAction.GitHub) || Actions.Contains(ContributionAction.Coffee)
            ? "That is a serious pile of words. If muesli has been saving your fingers and your flow, a GitHub star or a coffee helps keep it moving."
            : "That is a serious pile of words. If muesli has been saving your fingers and your flow, sharing your milestone helps more people find it.";
}

/// <summary>Matches the Mac dashboard's ContributionMilestonePolicy. One instance per app launch.</summary>
public sealed class ContributionMilestones(ContributionProgress progress)
{
    private const int Words = 1_000;
    private const int Meetings = 25;
    private ContributionTotals _totals;
    private bool _dismissed;

    public ContributionProgress Progress { get; private set; } = progress;
    public long? ShareCount => _totals.Words < Words ? null : _totals.Words / Words * Words;

    public void Refresh(ContributionTotals totals)
    {
        _totals = totals;
        var supportDone = Progress.GitHub && Progress.Coffee;
        Progress = Progress with
        {
            NextWords = supportDone && Progress.Tweet && Progress.LinkedIn
                ? null : Resolve(Progress.NextWords, totals.Words, Words),
            NextMeetings = supportDone ? null : Resolve(Progress.NextMeetings, totals.Meetings, Meetings)
        };
    }

    // Start above existing history on upgrade. Never replay a backlog or lower a target after deletion.
    private static long Resolve(long? target, long total, int interval) =>
        target is > 0 && target % interval == 0 && total - target < interval
            ? target.Value : (Math.Max(0, total) / interval + 1) * interval;

    public ContributionPrompt? Prompt
    {
        get
        {
            if (_dismissed) return null;
            if (_totals.Words >= Progress.NextWords)
                return new(MilestoneKind.Words, Progress.NextWords.Value, Actions(true));
            if (_totals.Meetings >= Progress.NextMeetings)
                return new(MilestoneKind.Meetings, Progress.NextMeetings.Value, Actions(false));
            return null;
        }
    }

    private List<ContributionAction> Actions(bool words)
    {
        var actions = new List<ContributionAction>();
        if (!Progress.GitHub) actions.Add(ContributionAction.GitHub);
        if (!Progress.Coffee) actions.Add(ContributionAction.Coffee);
        if (words && (Progress.GitHub || Progress.Coffee))
        {
            if (!Progress.Tweet) actions.Add(ContributionAction.Tweet);
            if (!Progress.LinkedIn) actions.Add(ContributionAction.LinkedIn);
        }
        return actions;
    }

    // Later advances just this milestone. A click leaves the other actions due on the next launch.
    public void Respond(ContributionAction? action)
    {
        if (Prompt is not { } prompt) return;
        if (action is null)
            Progress = prompt.Kind == MilestoneKind.Words
                ? Progress with { NextWords = null }
                : Progress with { NextMeetings = null };
        else if (prompt.Actions.Contains(action.Value)) RecordClick(action.Value);
        else return;
        _dismissed = true;
        Refresh(_totals);
    }

    public void ShareFromAbout(ContributionAction action)
    {
        if (ShareCount is null || action is not (ContributionAction.Tweet or ContributionAction.LinkedIn)) return;
        RecordClick(action);
        Refresh(_totals);
    }

    private void RecordClick(ContributionAction action) => Progress = action switch
    {
        ContributionAction.GitHub => Progress with { GitHub = true },
        ContributionAction.Coffee => Progress with { Coffee = true },
        ContributionAction.Tweet => Progress with { Tweet = true },
        ContributionAction.LinkedIn => Progress with { LinkedIn = true },
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
}

public static class ContributionLinks
{
    private const string Website = "https://muesli.works/windows";

    // The surrounding copy is English, including when Windows uses different digit grouping.
    internal static string Format(long count) => count.ToString("N0", CultureInfo.InvariantCulture);

    public static string Message(long words) =>
        $"I've dictated {Format(words)} words with muesli. It's fast, open source, on-device, and free to use. Try it: {Website}";

    public static Uri Destination(ContributionAction action, long count) => action switch
    {
        ContributionAction.GitHub => new("https://github.com/Muesli-HQ/muesli-windows"),
        ContributionAction.Coffee => new("https://buymeacoffee.com/phequals7"),
        ContributionAction.Tweet => new($"https://x.com/intent/tweet?text={Uri.EscapeDataString(Message(count))}"),
        ContributionAction.LinkedIn => new($"https://www.linkedin.com/feed/?shareActive=true&text={Uri.EscapeDataString(Message(count))}" +
            $"&url={Uri.EscapeDataString(Website)}&shareUrl={Uri.EscapeDataString(Website)}&linkOrigin=LI_BADGE"),
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
}
