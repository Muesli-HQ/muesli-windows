using Muesli.Windows.Cotypist;
using Muesli.Windows.Services.Shell;

namespace Muesli.Windows.Services;

public sealed record FeatureTourStep(
    string Id,
    string Eyebrow,
    string Title,
    string Message,
    string Glyph,
    string Route,
    string Target,
    IReadOnlyList<TourCalloutEdge> PreferredEdges,
    FeatureTourPicture? Picture = null);

public sealed record FeatureTourPicture(string Name, TimeSpan Length);

public static class FeatureTourCatalog
{
    public const int CurrentVersion = 3;
    public const string ReleaseVersion = "0.3.0";
    public const string AutoTypeStepId = "typeahead";
    public const string QuillGlyph = "";

    private static readonly TourCalloutEdge[] BesideSidebar =
        [TourCalloutEdge.Trailing, TourCalloutEdge.Leading, TourCalloutEdge.Below, TourCalloutEdge.Above];

    private static readonly TourCalloutEdge[] BelowFirst =
        [TourCalloutEdge.Below, TourCalloutEdge.Above, TourCalloutEdge.Trailing, TourCalloutEdge.Leading];

    private static readonly TourCalloutEdge[] AboveFirst =
        [TourCalloutEdge.Above, TourCalloutEdge.Below, TourCalloutEdge.Trailing, TourCalloutEdge.Leading];

    public static IReadOnlyList<FeatureTourStep> AllSteps { get; } =
    [
        new("ask-meetings", "CHAT", "Ask your meetings",
            "Chat with your saved meetings using the AI provider you choose. Attach meetings with @, and follow citations back to the passage they came from.",
            "\uE8F2", SidebarOrder.Chat, "NavChat", BesideSidebar),
        new("global-search", "SEARCH", "One search across muesli",
            "Use Search in the sidebar or press Ctrl+F to find saved dictations and meetings, then open a result at its source.",
            "\uE721", "timeline", "HistorySearchBox", BesideSidebar),
        new("import", "MEETINGS", "Bring in what you already have",
            "Choose Import to transcribe audio and video files, or to bring over notes, summaries and transcripts from a Granola export.",
            "\uE896", "meetings", "MeetingsImportButton", BelowFirst),
        new("meeting-screen-recording", "MEETINGS", "Keep the screen with your meeting",
            "During a meeting, open the recording page and choose Record Screen… to pick a window or display. The video is saved on this PC with the meeting, and recording starts only when you choose it.",
            "\uE7C8", "meetings", "NavMeetings", BesideSidebar),
        new("live-dictation", "HANDS-FREE DICTATION", "Words as you speak",
            "With a supported local model, turn on “Watch text appear during hands-free mode” to see words as you speak. Enabled cleanup runs when you stop.",
            "\uE720", "settings:dictation", "LiveDictationRow", AboveFirst),
        new("dictation-recordings", "DICTATIONS", "Replay and retranscribe a dictation",
            "Turn on Keep long dictation recordings and choose a minimum duration. In dictation history, play saved audio or choose Retranscribe with… to replace the transcript using a downloaded model.",
            "\uE81C", "settings:dictation", "DictationRecordingsSection", BelowFirst, Picture("recordings", 8.1)),
        new("app-formatting", "APP FORMATTING", "Dictation that fits each app",
            "Choose capitalization, the final period and a writing style for each app. Your rules apply when you dictate into that app.",
            "\uE8D2", "settings:dictation", "AppFormattingSection", AboveFirst),
        new(AutoTypeStepId, "EXPERIMENTAL", "A little help with your next words",
            "AutoType suggests text as you type, using a model on this PC. It is off until you turn it on.",
            "\uE765", "settings:experimental", "AutoTypeSection", AboveFirst),
        new("mcp-connections", "CHAT", "Bring your MCP servers into Chat",
            "Import a server from Codex or Claude Code, inspect and enable its tools, then select its @mention for one message. Tool arguments can include meeting details.",
            "\uEA86", "settings:experimental", "McpConnectionsSection", BelowFirst, Picture("mcp", 14.2)),
        new("quill", "QUILL", "Edit text by speaking",
            "Highlight text anywhere, hold the Quill shortcut and say what to change. The rewrite replaces your selection when you let go.",
            QuillGlyph, "shortcuts", "QuillCard", AboveFirst),
        new("spoken-shortcuts", "VOCABULARY", "Create a spoken shortcut",
            "Choose Shortcuts to give a phrase its own replacement. Say “studio link” to insert a full address when you dictate.",
            "\uE82D", "dictionary", "DictionarySectionPicker", BelowFirst, Picture("shortcuts", 5.6)),
        new("model-search", "DICTATION MODELS", "Find a model by dialect",
            "Search by input language or dialect. Try “Sichuan” to find a model that lists it. Nothing downloads until you ask for it.",
            "\uE721", "models", "ModelSearchField", BelowFirst, Picture("models", 5.6))
    ];

    private static FeatureTourPicture Picture(string name, double seconds) => new(name, TimeSpan.FromSeconds(seconds));

    public static IReadOnlyList<FeatureTourStep> Steps { get; } = StepsFor(CotypistAvailability.IsHelperBundled);

    public static IReadOnlyList<FeatureTourStep> StepsFor(bool autoTypeAvailable) =>
        AllSteps.Where(step => autoTypeAvailable || step.Id != AutoTypeStepId).ToArray();

    public static string DisplayVersion =>
        Version.TryParse(ReleaseVersion, out var version) && version.Build == 0 ? version.ToString(2) : ReleaseVersion;
}
