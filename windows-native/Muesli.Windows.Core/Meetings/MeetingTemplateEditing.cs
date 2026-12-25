namespace Muesli.Windows.Services;

public sealed record MeetingTemplateIcon(string Name, string Label, string Glyph);

public static class MeetingTemplateEditing
{
    public const string FallbackIconName = "square.and.pencil";
    private const string RetiredLaunchIconName = "rocket.fill";
    private const string LaunchIconName = "paperplane.fill";

    public static IReadOnlyList<MeetingTemplateIcon> Icons { get; } =
    [
        new(FallbackIconName, "Notes", "\uE70F"),
        new("person.2.fill", "1 to 1", "\uE716"),
        new("person.crop.circle.badge.questionmark", "Discovery", "\uE773"),
        new("briefcase.fill", "Hiring", "\uE821"),
        new("calendar", "Weekly", "\uE787"),
        new("figure.stand", "Stand-Up", "\uE805"),
        new("person.fill.questionmark", "Interview", "\uE77B"),
        new("person.fill.checkmark", "Review", "\uE8CF"),
        new("building.2.fill", "Business", "\uE731"),
        new("chart.line.uptrend.xyaxis", "Strategy", "\uEAFC"),
        new("dollarsign.circle", "Sales", "\uE8C7"),
        new("megaphone.fill", "Marketing", "\uE789"),
        new("hammer.fill", "Execution", "\uE90F"),
        new("shippingbox.fill", "Ops", "\uE7B8"),
        new("doc.text.fill", "Docs", "\uE8A5"),
        new("checklist", "Checklist", "\uE9D5"),
        new("lightbulb.fill", "Ideas", "\uEA80"),
        new("waveform.path.ecg", "Health", "\uE95E"),
        new("graduationcap.fill", "Learning", "\uE7BE"),
        new("globe", "Global", "\uE774"),
        new("phone.fill", "Calls", "\uE717"),
        new("message.fill", "Conversation", "\uE8BD"),
        new("person.3.fill", "Team", "\uE902"),
        new("target", "Goals", "\uF272"),
        new("flag.fill", "Milestones", "\uE7C1"),
        new("sparkles", "Enhanced", "\uE734"),
        new("wand.and.stars", "Creative", "\uE790"),
        new(LaunchIconName, "Launch", "\uE724"),
        new("gearshape.fill", "Systems", "\uE713"),
        new("folder.fill", "Projects", "\uE8B7"),
        new("clock.fill", "Timeline", "\uE823"),
        new("bolt.fill", "Sprint", "\uE945")
    ];

    public static MeetingTemplateIcon Icon(string? name)
    {
        var wanted = name?.Trim();
        if (wanted == RetiredLaunchIconName) wanted = LaunchIconName;
        return Icons.FirstOrDefault(icon => icon.Name == wanted) ?? Icons[0];
    }

    public static MeetingTemplateIcon? BuiltInIcon(string name) => name switch
    {
        "Auto" => Icon("sparkles"),
        "Standard Meeting Notes" => Icon("doc.text.fill"),
        "1:1" => Icon("person.2.fill"),
        "Customer Discovery" => Icon("person.crop.circle.badge.questionmark"),
        "Stand-up" => Icon("figure.stand"),
        "Weekly Team Meeting" => Icon("calendar"),
        "Hiring Interview" => Icon("briefcase.fill"),
        "Sales Call" => Icon("dollarsign.circle"),
        "Product Review" => Icon("shippingbox.fill"),
        "Incident Review" => Icon("bolt.fill"),
        _ => null
    };

    public static string? NameProblem(IEnumerable<PersistedMeetingTemplate> templates, string? templateId, string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "Enter a template name.";
        if (MeetingSummaryService.IsBuiltInTemplate(trimmed)) return $"“{trimmed}” is a built-in template. Choose another name.";
        return templates.Any(template => template.Id != templateId && SameName(template.Name, trimmed))
            ? $"A template called “{trimmed}” already exists."
            : null;
    }

    public static string? PromptProblem(string prompt) =>
        string.IsNullOrWhiteSpace(prompt) ? "Enter the prompt instructions for this template." : null;

    public static IReadOnlyList<PersistedMeetingTemplate> With(
        IReadOnlyList<PersistedMeetingTemplate> templates, PersistedMeetingTemplate saved) =>
        templates.Any(template => template.Id == saved.Id)
            ? templates.Select(template => template.Id == saved.Id ? saved : template).ToList()
            : [.. templates, saved];

    public static MuesliSettings FollowDefault(MuesliSettings settings, string previousName, string? currentName) =>
        SameName(settings.MeetingSummaryTemplate, previousName)
            ? settings with { MeetingSummaryTemplate = currentName ?? MeetingSummaryService.NormalizeTemplateName(null) }
            : settings;

    private static bool SameName(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
}
