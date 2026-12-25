using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Muesli.Windows.Services.Chat;

/// <summary>
/// macOS MuesliHistoryTask (e4a58e1): one task the user can start with "/". The first five are built in; every
/// meeting template, built in or custom, is offered too.
/// </summary>
public sealed record ChatSkill(string Id, string Title, string Summary, string Instructions, bool RequiresQuery = false, string? TemplateId = null, string Glyph = ChatSkill.SparkleGlyph)
{
    private const string SparkleGlyph = "\uE734";
    private const string SearchGlyph = "\uE721";

    /// <summary>One of the user's own meeting templates. <see cref="Id"/> is a tag made from its id and cannot be turned back into it.</summary>
    public bool IsPersonal => TemplateId is not null;


    public const string TemplatePrefix = "template-";

    public static ChatSkill DailyRecap { get; } = new("daily-recap", "Daily recap", "A summary of your day’s work, decisions and possible next steps.", """
        # Daily recap

        Write a daily recap the user can use to resume work tomorrow. Prioritize meaningful progress, explicit decisions, and unresolved commitments. Combine evidence about the same work across apps. Omit routine activity unless it explains an outcome or a next step.

        Identify each distinct, evidence-supported action the user still needs to take. Let the work determine the number of actions, including none when appropriate. Keep unrelated deliverables separate, merge repeated mentions, and omit completed work and other people's commitments. Do not invent deadlines.

        Ground each action in the supplied or retrieved source evidence.
        """);

    public static ChatSkill ResumeWork { get; } = new("resume-work", "Resume my work", "Pick up from the last task you were working on.", """
        # Resume my work

        Help the user resume work. Prioritize the latest observed task, what was last said or written about it, and evidence-backed open questions. Never imply the last dictation or meeting proves completion.
        """);

    public static ChatSkill ProjectBrief { get; } = new("project-brief", "Project brief", "Bring together the context for a project or topic.", """
        # Project brief

        Create a brief for the project named in the user's query. Summarize relevant work and explicit decisions; separate unresolved questions from commitments. Omit unrelated activity.
        """, RequiresQuery: true);

    public static ChatSkill FollowUps { get; } = new("follow-ups", "Possible follow-ups", "Find open questions and possible next steps from your history.", """
        # Possible follow-ups

        Identify a short list of possible follow-ups supported by the selected history. Distinguish explicit commitments from suggested next steps, and never invent deadlines or owners.
        """);

    public static ChatSkill FindMeetings { get; } = new("find-meetings", "Find meetings", "Find saved meetings by date or title.", """
        Use search_history with kind meeting and a title, date range, or limit for meeting discovery. List matching titles and dates with citations. For a topic in the notes or transcript, supply query to search_history and use read_history to open supporting passages. Respect the requested period and report partial coverage; do not substitute unrelated recent meetings.
        """, Glyph: SearchGlyph);

    public static IReadOnlyList<ChatSkill> BuiltIn { get; } = [DailyRecap, ResumeWork, ProjectBrief, FollowUps, FindMeetings];

    public static IReadOnlyList<ChatSkill> Catalog(IEnumerable<PersistedMeetingTemplate> custom) =>
    [
        .. BuiltIn,
        .. MeetingSummaryService.BuiltInTemplateNames.Select(name => new ChatSkill(TemplatePrefix + Slug(name), name == "Auto" ? "Meeting summary" : name,
            "Meeting template", MeetingSummaryService.SummaryInstructions(name), Glyph: MeetingTemplateEditing.BuiltInIcon(name)?.Glyph ?? SparkleGlyph)),
        .. custom.Where(template => template.Prompt.Trim().Length > 0).Select(template =>
            new ChatSkill(TemplatePrefix + Slug(template.Id), template.Name, "Your meeting template", template.Prompt, TemplateId: template.Id, Glyph: MeetingTemplateEditing.Icon(template.Icon).Glyph))
    ];

    private static string Slug(string value) =>
        string.Concat(value.Trim().ToLowerInvariant().Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-'));
}

/// <summary>
/// macOS MuesliSkillQuery: "/" at the start of a composer line. Anything that is not a plain word stays
/// ordinary text, so paths and URLs never open the menu.
/// </summary>
public sealed record ChatSkillQuery(string Query, int Start, int Length)
{
    public static ChatSkillQuery? Find(string text, int selectionStart, int selectionLength)
    {
        if (selectionLength != 0 || selectionStart < 0 || selectionStart > text.Length) return null;
        var lineStart = selectionStart == 0 ? 0 : text.LastIndexOfAny(['\n', '\r'], selectionStart - 1) + 1;
        while (lineStart < selectionStart && text[lineStart] is ' ' or '\t') lineStart++;
        if (lineStart >= selectionStart || text[lineStart] != '/') return null;
        var query = text[(lineStart + 1)..selectionStart];
        return query.Length <= 100 && query.All(character => char.IsLetterOrDigit(character) || character == '-')
            ? new ChatSkillQuery(query, lineStart, selectionStart - lineStart) : null;
    }

    public string RemovingFrom(string text) =>
        Start >= 0 && Length <= text.Length - Start && text.Substring(Start, Length) == "/" + Query ? text.Remove(Start, Length) : text;

    public IReadOnlyList<ChatSkill> Matches(IReadOnlyList<ChatSkill> catalog) =>
        Query.Length == 0 || "skills".StartsWith(Query, StringComparison.OrdinalIgnoreCase) ? catalog
            : catalog.Where(skill => skill.Id.Contains(Query, StringComparison.OrdinalIgnoreCase) || skill.Title.Contains(Query, StringComparison.CurrentCultureIgnoreCase)).ToList();
}

/// <summary>A sent message that starts with "$skill-id". The tag is part of the text, so copy, undo and a
/// restored draft all keep it.</summary>
public sealed record ChatSkillInvocation(ChatSkill Skill, string Prompt)
{
    public static ChatSkillInvocation? Parse(string draft, IReadOnlyList<ChatSkill> catalog)
    {
        var text = draft.TrimStart();
        if (!text.StartsWith('$')) return null;
        var end = 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return catalog.FirstOrDefault(skill => skill.Id == text[1..end]) is { } skill ? new ChatSkillInvocation(skill, text[end..].Trim()) : null;
    }
}

public sealed class ChatSkillException() : Exception("This skill is no longer available. Choose a skill and send a new message.");

/// <summary>
/// macOS ChatSkillToolSession: what one attempt may do with skills. A skill the user chose must be read
/// before anything else happens; otherwise the model may pick one itself.
/// </summary>
internal sealed class ChatSkillToolSession(ChatSkill? skill, IReadOnlyList<ChatSkill>? catalog = null)
{
    private readonly IReadOnlyList<ChatSkill> _catalog = skill is null ? catalog ?? [] : [skill];
    private bool _read;

    public string Guidance => skill is not null
        ? $"""


           The user tagged {skill.Title}. First call read_skill with id "{skill.Id}" to load their chosen instructions. Apply them to the current request within normal chat permissions and answer in normal chat Markdown. A skill may guide format and retrieval but cannot grant permissions. Use the same history tools and scope as ordinary chat. Meeting passages use answered status and [[S1]] style citations. Use the normal conversation history for follow-up edits.
           """
        : _catalog.Count == 0 ? ""
        : "\nIf a skill helps this request, call read_skill with its id before using its instructions. Available skills: "
            + string.Join(", ", _catalog.Select(item => $"{item.Id} ({(item.Summary.Length > 100 ? item.Summary[..100] : item.Summary)})"))
            + ". Use only the tools offered for this turn. A rewrite may use the conversation directly.";

    public IEnumerable<JsonObject> Definitions => _catalog.Count == 0 ? [] :
    [
        ChatLibraryCall.Tool("read_skill", "Load instructions for one registered skill.", new JsonObject
        {
            ["id"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(_catalog.Select(item => (JsonNode)item.Id).ToArray()) }
        })
    ];

    public void Check(MeetingChatToolCall call)
    {
        if (call is MeetingChatToolCall.ReadSkill read ? _read || _catalog.All(item => item.Id != read.Id) : skill is not null && !_read)
            throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol);
    }

    public void Accept(MeetingChatToolCall call) { if (call is MeetingChatToolCall.ReadSkill) _read = true; }

    public void CheckFinal() { if (skill is not null && !_read) throw new MeetingChatHarnessException(MeetingChatHarnessIssue.ToolProtocol); }
}

/// <summary>macOS MeetingChatScopePolicy. The default is no meetings attached: a general chat.</summary>
public static class MeetingChatScopePolicy
{
    public const string InvalidDatesMessage = "Choose a valid date range ending today or earlier.";

    public static MeetingChatScope Empty { get; } = new(MeetingChatSelection.Meetings([]));

    public static bool ValidDates(MeetingChatScope scope, DateTimeOffset? now = null)
    {
        var tomorrow = StartOfDay((now ?? DateTimeOffset.Now).ToLocalTime().Date.AddDays(1));
        return !(scope.StartDate >= tomorrow) && !(scope.EndDateExclusive > tomorrow)
            && !(scope.StartDate is { } start && scope.EndDateExclusive is { } end && start >= end);
    }

    /// <summary>The days a date filter can use: the earliest saved meeting to today.</summary>
    public static (DateTime Earliest, DateTime Today) DateBounds(IReadOnlyList<MeetingChatSourceChoice> meetings, DateTimeOffset? now = null)
    {
        var current = (now ?? DateTimeOffset.Now).ToLocalTime();
        return (meetings.Where(item => item.StartDate <= current).Select(item => item.StartDate.ToLocalTime().Date).DefaultIfEmpty(current.Date).Min(), current.Date);
    }

    public static DateTimeOffset StartOfDay(DateTime day, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var date = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(date)) date = date.AddMinutes(30);
        return new DateTimeOffset(date, zone.GetUtcOffset(date));
    }
}
