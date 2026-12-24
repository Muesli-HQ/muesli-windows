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
    IReadOnlyList<TourCalloutEdge> PreferredEdges);

public static class FeatureTourCatalog
{
    public const int CurrentVersion = 3;
    public const string ReleaseVersion = "0.3.0";
    public const string AutoTypeStepId = "typeahead";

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
            "\uE720", "settings:dictation", "BufferedLiveDictationToggle", AboveFirst),
        new("app-formatting", "APP FORMATTING", "Dictation that fits each app",
            "Choose capitalization, the final period and a writing style for each app. Your rules apply when you dictate into that app.",
            "\uE8D2", "settings:dictation", "ManageAppFormattingButton", AboveFirst),
        new(AutoTypeStepId, "EXPERIMENTAL", "A little help with your next words",
            "AutoType suggests text as you type, using a model on this PC. It is off until you turn it on.",
            "\uE765", "settings:dictation", "CotypistToggle", AboveFirst),
        new("quill", "QUILL", "Edit text by speaking",
            "Highlight text anywhere, hold the Quill shortcut and say what to change. The rewrite replaces your selection when you let go.",
            "\uE70F", "shortcuts", "QuillToggle", AboveFirst),
        new("spoken-shortcuts", "VOCABULARY", "Create a spoken shortcut",
            "Choose Shortcuts to give a phrase its own replacement. Say “studio link” to insert a full address when you dictate.",
            "\uE82D", "dictionary", "DictionarySectionPicker", BelowFirst),
        new("asr-models", "MODELS", "Pick the speech model that suits you",
            "Compare local models for dictation, live captions and final meeting transcripts. Nothing downloads until you ask for it.",
            "\uE950", "models", "ModelsRolePicker", BelowFirst)
    ];

    public static IReadOnlyList<FeatureTourStep> Steps { get; } = StepsFor(CotypistAvailability.IsHelperBundled);

    public static IReadOnlyList<FeatureTourStep> StepsFor(bool autoTypeAvailable) =>
        AllSteps.Where(step => autoTypeAvailable || step.Id != AutoTypeStepId).ToArray();

    public static string DisplayVersion =>
        Version.TryParse(ReleaseVersion, out var version) && version.Build == 0 ? version.ToString(2) : ReleaseVersion;
}
