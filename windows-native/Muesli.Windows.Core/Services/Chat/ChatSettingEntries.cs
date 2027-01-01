using System.Globalization;
using System.Text.Json.Nodes;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Services;
using static Muesli.Windows.Services.Chat.ChatSettingEntry;

namespace Muesli.Windows.Services.Chat;

/// <summary>One value a setting can take. <see cref="Problem"/> says why it cannot be chosen now.</summary>
/// <param name="Family">
/// Names a large set of similar choices, to keep answers short: those that can be chosen are listed without their
/// labels, and those that cannot as this one name. Every value and label can still be used.
/// </param>
internal sealed record ChatSettingChoice(string Value, string? Label = null, string? Problem = null, string? Family = null);

/// <summary>The settings with the change made, or why it was refused. An equal record means nothing changed.</summary>
/// <param name="Unavailable">The value is a real one, but something it needs is missing on this PC.</param>
internal readonly record struct ChatSettingChange(MuesliSettings? Settings, string? Problem, bool Unavailable = false)
{
    public static implicit operator ChatSettingChange(MuesliSettings settings) => new(settings, null);
    public static ChatSettingChange Refuse(string problem) => new(null, problem);
    public static ChatSettingChange Missing(string problem) => new(null, problem, true);
}

internal sealed record ChatSettingEntry(string Id, string Label, string Page)
{
    /// <summary>More words the setting is found by.</summary>
    public string About { get; init; } = "";

    /// <summary>The Mac's id, where it means the same thing.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>Choices that never vary. A setting with neither these nor <see cref="Live"/> has a range or a format.</summary>
    public IReadOnlyList<ChatSettingChoice>? Fixed { get; init; }

    /// <summary>Choices that depend on this PC or on other settings.</summary>
    public Func<MuesliSettings, ChatSettingsHost, IReadOnlyList<ChatSettingChoice>>? Live { get; init; }
    public (int Min, int Max, string Unit)? Range { get; init; }

    /// <summary>How to write a value that is not simply one of the choices.</summary>
    public string? Format { get; init; }
    public Func<ChatSettingsHost, JsonArray>? Models { get; init; }

    public required Func<MuesliSettings, ChatSettingsHost, string> Read { get; init; }

    /// <summary>What a search shows instead of a device or template name.</summary>
    public Func<MuesliSettings, string>? Summary { get; init; }
    public required Func<MuesliSettings, string, ChatSettingsHost, ChatSettingChange> Write { get; init; }

    /// <summary>What really happens, when that is not simply the saved value.</summary>
    public Func<MuesliSettings, ChatSettingsHost, string?>? Effect { get; init; }
    public Func<MuesliSettings, ChatSettingsHost, bool>? NeedsRestart { get; init; }
    public string Applies { get; init; } = "now";

    /// <summary>Saves through the app's own service. False when there is none, so the settings are saved directly.</summary>
    public Func<MuesliSettings, ChatSettingsHost, bool>? Save { get; init; }

    /// <summary>Makes a saved change live. When it fails, <see cref="Restore"/> puts the old value back.</summary>
    public Func<ChatSettingsHost, bool>? Apply { get; init; }

    /// <summary>The settings as they are now, with this setting as it was before.</summary>
    public Func<MuesliSettings, MuesliSettings, MuesliSettings>? Restore { get; init; }

    // ── Settings chat may not change by itself (ChatProtectedSettingEntries) ────────────────────

    public ChatSettingAccess Access { get; init; }

    /// <summary>What the user is shown before a <see cref="ChatSettingAccess.Confirm"/> change: the settings now, and with the change.</summary>
    public Func<MuesliSettings, MuesliSettings, ChatSettingsHost, ChatModelCheck, ChatSettingReview>? Review { get; init; }

    /// <summary>Looks up the model the changed settings would use, where that takes a server on this PC.</summary>
    public Func<MuesliSettings, ChatSettingsHost, CancellationToken, Task<ChatModelCheck>>? Verify { get; init; }

    /// <summary>What the user can do in Settings when the choices here are not enough.</summary>
    public string? Elsewhere { get; init; }

    /// <summary>Everything else the approval relies on. When it differs afterwards, the approval is void. Compared in memory only.</summary>
    public Func<MuesliSettings, object>? DependsOn { get; init; }

    /// <summary>For a setting Windows owns: the settings with what Windows really does, and why it cannot be changed now.</summary>
    public Func<MuesliSettings, ChatSettingsHost, CancellationToken, Task<(MuesliSettings Settings, string? Problem)>>? Actual { get; init; }

    /// <summary>Changes Windows, before the settings file is saved.</summary>
    public Func<MuesliSettings, ChatSettingsHost, Task>? ApplyFirst { get; init; }

    /// <summary>The control only the user operates.</summary>
    public ChatSettingRoute? Route { get; init; }

    // ── Shapes ──────────────────────────────────────────────────────────────────────────────────

    internal static ChatSettingEntry Menu(string id, string label, string page, IReadOnlyList<string> options,
        Func<MuesliSettings, string> read, Func<MuesliSettings, string, MuesliSettings> write) => new(id, label, page)
    {
        Fixed = [.. options.Select(option => new ChatSettingChoice(option))], Read = (s, _) => read(s), Write = (s, v, _) => write(s, v)
    };

    internal static ChatSettingEntry Toggle(string id, string label, string page, Func<MuesliSettings, bool> read, Func<MuesliSettings, bool, MuesliSettings> write) =>
        Menu(id, label, page, ["true", "false"], s => read(s) ? "true" : "false", (s, v) => write(s, v == "true"));
}

/// <summary>
/// The 67 preferences chat knows: 37 it changes when the user asks, and those in
/// <see cref="ChatProtectedSettingEntries"/>, which need the user at this PC. It is a list of what is allowed, so
/// anything else, such as Computer Use, is unknown to chat.
/// </summary>
internal static class ChatSettingEntries
{
    internal const string General = "Settings > General";
    private const string Appearance = "Settings > Appearance";
    internal const string Dictation = "Settings > Dictation";
    internal const string Meetings = "Settings > Meetings";
    private const string Shortcuts = "Shortcuts";
    private const string Models = "Models";

    private const string NextDictation = "the next dictation";
    private const string NextMeeting = "the next meeting";
    private const string NextTranscription = "the next transcription";
    private const string NotDownloaded = "Not downloaded. The user can download it in Models.";
    private const string ShortcutFormat = "Modifiers and a key, such as Ctrl+Shift+D";

    /// <summary>The colors in Settings, by the names shown there.</summary>
    private static readonly (string Hex, string Name)[] Colors =
    [
        ("1e1e2e", "default"), ("2563eb", "blue"), ("ef4444", "red"), ("f59e0b", "amber"),
        ("10b981", "green"), ("8b5cf6", "purple"), ("ec4899", "pink")
    ];

    private static readonly IReadOnlyList<ChatSettingEntry> Direct =
    [
        Menu("theme", "App theme", Appearance, ["system", "light", "dark"], s => s.Theme, (s, v) => s with { Theme = v }) with
        {
            About = "appearance dark mode light mode", Aliases = ["appearance"]
        },
        Toggle("open_dashboard_on_launch", "Open the window when Muesli starts", General, s => s.OpenDashboardOnLaunch, (s, v) => s with { OpenDashboardOnLaunch = v }) with
        {
            About = "dashboard launch startup window", Aliases = ["open_dashboard"], Applies = "the next launch"
        },
        Toggle("sound_effects", "Play dictation sounds", Appearance, s => s.SoundEnabled, (s, v) => s with { SoundEnabled = v }) with
        {
            About = "recording start stop cue audio", Aliases = ["sound"]
        },
        Toggle("floating_indicator", "Show the floating indicator", Appearance, s => s.ShowFloatingIndicator, (s, v) => s with { ShowFloatingIndicator = v }) with
        {
            About = "recording pill overlay", Aliases = ["show_floating_indicator"]
        },
        Menu("indicator_style", "Floating indicator style", Appearance, ["classic", "minimal"], s => s.IndicatorStyle, (s, v) => s with { IndicatorStyle = v }) with
        {
            About = "pill look"
        },
        Toggle("indicator_hotkey_hint", "Show the shortcut on the floating indicator", Appearance, s => s.ShowHotkeyOnFloatingIndicator, (s, v) => s with { ShowHotkeyOnFloatingIndicator = v }) with
        {
            About = "hint label hover", Aliases = ["show_hotkey_hover"]
        },
        Toggle("live_waveform_on_hover", "Show transcript on hover", Meetings, s => s.ShowLiveWaveformOnHover, (s, v) => s with { ShowLiveWaveformOnHover = v }) with
        {
            // The id is the name this setting had first. Saved chats use it, so it stays.
            About = "meeting indicator pill live waveform", Aliases = ["show_transcript_on_hover", "transcript_on_hover", "Show transcript on hover"]
        },
        new("recording_mode", "Dictation recording mode", Shortcuts)
        {
            About = "hold to talk press to toggle activation", Aliases = ["dictation_activation"],
            Live = (s, _) =>
            [
                new(DictationRecordingModes.HoldToTalk, "Hold to talk"),
                new(DictationRecordingModes.PressToToggle, "Press to toggle", DictationRecordingModes.IsCombination(s.Hotkey) ? null : DictationRecordingModes.ToggleNeedsCombination)
            ],
            Read = (s, _) => DictationRecordingModes.Normalize(s.DictationRecordingMode),
            Write = (s, v, _) => s with { DictationRecordingMode = v },
            Effect = (s, _) => DictationRecordingModes.IsToggleActive(s) ? DictationRecordingModes.PressToToggle : DictationRecordingModes.HoldToTalk
        },
        Toggle("double_tap_dictation", "Hands-free dictation by double tapping the shortcut", Shortcuts, s => s.EnableDoubleTapDictation, (s, v) => s with { EnableDoubleTapDictation = v }),
        Number("activation_delay_ms", "Shortcut activation delay in milliseconds", Dictation,
            (HotkeyTriggerTiming.MinThresholdMilliseconds, HotkeyTriggerTiming.MaxThresholdMilliseconds, "ms"),
            s => s.HotkeyTriggerThresholdMs, (s, v) => s with { HotkeyTriggerThresholdMs = v }) with
        {
            About = "hold threshold", Aliases = ["dictation_activation_delay_ms"]
        },
        Menu("paste_shortcut", "How dictated text is pasted", Dictation, PasteShortcuts.All, s => s.PasteShortcut, (s, v) => s with { PasteShortcut = v }) with
        {
            About = "paste method keys", Applies = NextDictation
        },
        Menu("dictation_output", "What the dictation shortcut does", Dictation, [DictationOutputModes.Paste, DictationOutputModes.VoiceNote],
            s => s.DictationOutputMode, (s, v) => s with { DictationOutputMode = v }) with
        {
            About = "paste text or save voice note", Applies = NextDictation
        },
        Toggle("remove_filler_words", "Remove filler words", Dictation, s => s.RemoveFillerWords, (s, v) => s with { RemoveFillerWords = v }) with
        {
            About = "um uh", Applies = NextTranscription, Effect = (s, _) => s.RemoveFillerWords ? HostedSkip(s) : null
        },
        Toggle("pause_media_while_dictating", "Pause media while dictating", Dictation, s => s.PauseMediaDuringDictation, (s, v) => s with { PauseMediaDuringDictation = v }) with
        {
            About = "music video playback", Aliases = ["pause_media"], Applies = NextDictation
        },
        Toggle("mute_audio_while_dictating", "Mute system audio while dictating", Dictation, s => s.MuteSystemAudioDuringDictation, (s, v) => s with { MuteSystemAudioDuringDictation = v }) with
        {
            About = "volume speakers", Aliases = ["mute_audio"], Applies = NextDictation
        },
        Toggle("meeting_detection", "Offer to record when a meeting is detected", Meetings, s => s.AutoMeetingDetectionEnabled, (s, v) => s with { AutoMeetingDetectionEnabled = v }) with
        {
            About = "detect call notification"
        },

        new("accent_color", "Accent color", Appearance)
        {
            About = "highlight recording colour", Fixed = [.. Colors.Select(color => new ChatSettingChoice(color.Name))],
            Read = (s, _) => Colors.FirstOrDefault(color => color.Hex == Hex(s)).Name ?? "custom",
            Write = (s, v, _) => s with { RecordingColorHex = Colors.First(color => color.Name == v).Hex },
            Effect = (s, _) => "#" + Hex(s)
        },
        new("indicator_position", "Floating indicator position", Appearance)
        {
            About = "pill screen corner place move",
            Live = (s, _) => [.. FloatingIndicatorLayout.PositionChoices(s).Select(position => new ChatSettingChoice(position))],
            Read = (s, _) => FloatingIndicatorLayout.PositionChoice(s),
            Write = (s, v, _) => s with { IndicatorAnchor = v },
            Effect = (s, _) => s.ShowFloatingIndicator ? null : "Saved. The floating indicator is off."
        },
        Microphone("dictation_microphone", "Dictation microphone", Dictation, s => s.MicrophoneName, (s, v) => s with { MicrophoneName = v }) with { Applies = NextDictation },
        // Blank is Automatic. Null would inherit the dictation microphone.
        Microphone("meeting_microphone", "Meeting microphone", Meetings, s => s.MeetingMicrophoneName ?? s.MicrophoneName, (s, v) => s with { MeetingMicrophoneName = v ?? "" }) with { Applies = NextMeeting },
        Toggle("dictionary_suggestions", "Suggest vocabulary words from corrections", Dictation, s => s.EnableDictionaryCorrectionPrompts, (s, v) => s with { EnableDictionaryCorrectionPrompts = v }) with
        {
            About = "dictionary learn spelling", Aliases = ["vocabulary_suggestions", "Vocabulary suggestions", "Dictionary suggestions"], Applies = NextDictation,
            Effect = (s, _) => s is { EnableDictionaryCorrectionPrompts: true, PrivateMode: true } ? "Paused while privacy mode is on." : null
        },
        Toggle("transcript_cleanup", "Clean up transcripts on this PC", Dictation, s => s.EnableLocalCleanup, (s, v) => s with { EnableLocalCleanup = v }) with
        {
            About = "local AI cleanup punctuation formatting post-processing", Applies = NextTranscription,
            Effect = (s, host) => !s.EnableLocalCleanup ? null
                : !host.IsCleanupEngineAvailable() ? "On, but the cleanup engine is unavailable on this PC."
                : !host.IsCleanupModelInstalled(s.CleanupModelId) ? "On, but the cleanup model is not downloaded. The user can download it in Models."
                : HostedSkip(s)
        },
        TranscriptionModel("dictation_model", "Dictation transcription model", Dictation, false, s => s.DictationModelId, (s, v) => s with { DictationModelId = v }) with
        {
            About = "local speech recognition engine voice", Applies = NextDictation,
            Effect = (s, host) => ModelProblem(s.DictationModelId, host) is { } issue ? "Not ready. " + issue
                : DictationProviders.IsHosted(s.DictationProvider) ? $"Used only as the fallback: {DictationProviders.Label(s.DictationProvider)} transcribes dictation."
                : null
        },
        TranscriptionModel("meeting_model", "Meeting transcription model", Meetings, true, s => s.FinalMeetingModelId, (s, v) => s with { FinalMeetingModelId = v }) with
        {
            About = "final transcript speech recognition engine gaps import, not notes", Applies = NextMeeting, Effect = MeetingTranscript
        },
        new("live_transcript", "Live transcript model", Meetings)
        {
            About = "streaming transcription captions during meetings, final saved", Applies = NextMeeting,
            Live = (_, host) =>
            [
                new("off", "Off"),
                .. StreamingModelCatalog.Models.Select(model => new ChatSettingChoice(model.Id, model.DisplayName, host.IsLiveModelReady(model) ? null : NotDownloaded))
            ],
            Read = (s, _) => StreamingModelCatalog.Get(s.LiveMeetingModelId)?.Id ?? "off",
            Write = (s, v, _) => s with { LiveMeetingModelId = v == "off" ? null : v },
            Effect = MeetingTranscript
        },
        new("meeting_template", "Meeting notes template", Meetings)
        {
            About = "summary format", Applies = "the next meeting notes",
            Live = (_, host) => Templates(host),
            Read = (s, host) => SavedTemplate(s, host) ?? "missing",
            Summary = s => MeetingSummaryService.IsBuiltInTemplate(s.MeetingSummaryTemplate) ? MeetingSummaryService.NormalizeTemplateName(s.MeetingSummaryTemplate) : "custom template",
            // Meetings look a template up by its name, so that is what is saved.
            Write = (s, v, host) => s with { MeetingSummaryTemplate = host.Templates().FirstOrDefault(template => template.Id == v)?.Name.Trim() ?? v },
            Effect = (s, host) => SavedTemplate(s, host) is not { } saved ? "The saved template no longer exists."
                : MeetingSummaryService.IsBuiltInTemplate(saved) && s.MeetingSummaryPromptOverride.Trim().Length > 0 ? "Custom notes instructions in Settings are used instead of built-in templates."
                : null
        },
        new("export_format", "Automatic export file format", Meetings)
        {
            About = "markdown pdf meeting files", Applies = "the next export",
            Fixed = [new(AutoExportFileFormats.Markdown, "Markdown"), new(AutoExportFileFormats.Pdf, "PDF"), new(AutoExportFileFormats.MarkdownAndPdf, "Markdown and PDF")],
            Read = (s, _) => AutoExportFileFormats.Resolve(s),
            Write = (s, v, _) => s with { AutoExportFileFormat = v, AutoExportPdfEnabled = AutoExportFileFormats.IncludesPdf(v) },
            Effect = (s, _) => s.AutoExportMarkdownEnabled ? null : "Saved. Automatic export is off, and only the user can turn it on in Settings."
        },
        new("muted_meeting_apps", "Apps whose detected meetings are ignored", Meetings)
        {
            About = "mute do not notify call detection " + string.Join(' ', MeetingDetectionApps.All.Select(app => app.Name)),
            Fixed = [.. MeetingDetectionApps.All.Select(app => new ChatSettingChoice(app.Id, app.Name))],
            Format = "One app per change: <app>=true mutes it, <app>=false allows it again.",
            Read = (s, _) => MeetingDetectionApps.All.Where(app => Muted(s, app.Id)).Select(app => app.Id).ToList() is { Count: > 0 } muted ? string.Join(", ", muted) : "none",
            Write = MuteApp,
            Effect = (s, _) => s.AutoMeetingDetectionEnabled ? null : "Saved. Meeting detection is off, so no app is watched."
        },
        Number("meeting_hook_timeout", "Post-meeting script timeout in seconds", Meetings, (1, 600, "seconds"),
            s => s.PostMeetingHookTimeoutSeconds, (s, v) => s with { PostMeetingHookTimeoutSeconds = v }) with
        {
            About = "hook automation", Applies = NextMeeting,
            Effect = (s, _) => s.PostMeetingHookEnabled ? null : "Saved. The post-meeting script is off, and only the user can turn it on in Settings."
        },
        new("dictation_hotkey", "Dictation shortcut", Shortcuts)
        {
            About = "keyboard key hotkey binding", Format = ShortcutFormat + ", or a single key such as F8 or Right Ctrl.",
            Read = (s, _) => Gesture(s.Hotkey),
            Write = DictationShortcut,
            Apply = host => host.ApplyDictationShortcut(),
            Restore = (now, before) => now with { Hotkey = before.Hotkey },
            Effect = (s, host) => !s.EnablePushToTalk ? "Saved. Muesli is not listening for it because push_to_talk is off."
                : !host.IsDictationShortcutListening() ? "Saved, but Windows is not letting Muesli listen for it."
                : Gesture(s.Hotkey) == "Right Alt" ? "Right Alt. On keyboards with AltGr it also types special characters."
                : null
        },
        Toggle("push_to_talk", "Listen for the dictation shortcut", Shortcuts, s => s.EnablePushToTalk, (s, v) => s with { EnablePushToTalk = v }) with
        {
            About = "enable disable hotkey keyboard",
            Write = (s, v, host) =>
            {
                if (v == "true" && !s.EnablePushToTalk)
                {
                    if (MeetingRecordingShortcut.TakesMeetingShortcut(s.Hotkey, s))
                        return ChatSettingChange.Refuse("The meeting shortcut already uses these keys.");
                    if (GestureProblem(s.Hotkey, host) is { } problem) return ChatSettingChange.Refuse(problem);
                }
                return s with { EnablePushToTalk = v == "true" };
            },
            Effect = (s, host) => !s.EnablePushToTalk ? "Off. Dictation still starts from the dashboard and the tray."
                : host.IsDictationShortcutListening() ? null : "On, but Windows is not letting Muesli listen for the shortcut."
        },
        Toggle("meeting_shortcut", "Listen for the meeting shortcut", Shortcuts, s => s.MeetingRecordingHotkeyEnabled, (s, v) => s with { MeetingRecordingHotkeyEnabled = v }) with
        {
            About = "enable disable hotkey keyboard start stop recording",
            Write = (s, v, host) => v == "true" && !s.MeetingRecordingHotkeyEnabled && MeetingShortcutProblem(s.MeetingRecordingHotkey, s, host) is { } problem
                ? ChatSettingChange.Refuse(problem) : s with { MeetingRecordingHotkeyEnabled = v == "true" },
            Apply = host => host.ApplyMeetingShortcut(),
            Restore = (now, before) => now with { MeetingRecordingHotkeyEnabled = before.MeetingRecordingHotkeyEnabled },
            Effect = (s, host) => s.MeetingRecordingHotkeyEnabled && !host.IsMeetingShortcutListening() ? "On, but Windows is not letting Muesli listen for the shortcut." : null
        },
        new("meeting_hotkey", "Meeting recording shortcut", Shortcuts)
        {
            About = "keyboard key hotkey binding start stop", Format = ShortcutFormat + ".",
            Read = (s, _) => Gesture(s.MeetingRecordingHotkey),
            Write = (s, v, host) => SameGesture(v, s.MeetingRecordingHotkey) ? s
                : MeetingShortcutProblem(v, s, host) is { } problem ? ChatSettingChange.Refuse(problem)
                : s with { MeetingRecordingHotkey = Gesture(v) },
            Apply = host => host.ApplyMeetingShortcut(),
            Restore = (now, before) => now with { MeetingRecordingHotkey = before.MeetingRecordingHotkey },
            Effect = (s, host) => !s.MeetingRecordingHotkeyEnabled ? "Saved. Muesli is not listening for it because meeting_shortcut is off."
                : host.IsMeetingShortcutListening() ? null : "Saved, but Windows is not letting Muesli listen for it."
        },
        new("cleanup_on_device_model", "On-device cleanup model", Models)
        {
            About = "transcript_cleanup post-processing", Applies = NextTranscription,
            Live = (_, host) => [.. CleanupModelCatalog.Models.Select(model => new ChatSettingChoice(model.Id, model.DisplayName,
                !host.IsCleanupEngineAvailable() ? "The cleanup engine is unavailable on this PC." : host.IsCleanupModelReady(model) ? null : NotDownloaded))],
            Read = (s, _) => CleanupModelCatalog.Get(s.CleanupModelId)?.Id ?? "none",
            Write = (s, v, _) => s with { CleanupModelId = v },
            Save = (s, host) => Via(host.SelectCleanupModel, s.CleanupModelId),
            Effect = (s, host) => CleanupModelCatalog.Get(s.CleanupModelId) is { } model && !host.IsCleanupModelReady(model) ? "Not ready. " + NotDownloaded
                : s.EnableLocalCleanup ? null : "Saved. transcript_cleanup is off."
        },
        new("model_language", "Recognition language for each model", Models)
        {
            About = "spoken transcription languages dictate " + string.Join(' ', LanguageModels.SelectMany(ModelLanguageSupport.OptionsFor).Select(option => option.Label).Distinct()),
            Format = "One model per change: <model id>=<language code>.", Applies = NextTranscription,
            // Models that share a list are grouped, so the answer fits a small local model.
            Models = host => new JsonArray([.. LanguageModels.GroupBy(model => string.Join(' ', ModelLanguageSupport.OptionsFor(model).Select(option => option.Code))).Select(group => (JsonNode)new JsonObject
            {
                ["languages"] = group.Key, ["ids"] = new JsonArray([.. group.Select(model => (JsonNode)model.Id)]),
                ["downloaded"] = new JsonArray([.. group.Where(host.IsModelReady).Select(model => (JsonNode)model.Id)])
            })]),
            Read = (s, _) => string.Join(", ", LanguageModels.Select(model => $"{model.Id}={Language(s, model)}")),
            // The value is long, so it is not repeated.
            Effect = (_, _) => "Each model uses its saved language.",
            Summary = s => TranscriptionModelCatalog.TryGet(s.DictationModelId, out var model) ? $"{model.Id}={Language(s, model)}" : "",
            Write = SetLanguage
        },
        new("transcription_acceleration", "Transcription acceleration", Models)
        {
            About = "gpu cpu nvidia cuda graphics card execution provider speed", Applies = "after a restart",
            Live = (_, host) => [new("auto", "Automatic"), new("cpu", "CPU only"), new("cuda", "NVIDIA CUDA", host.Acceleration().CudaProblem)],
            Read = (s, _) => ExecutionProviderService.ToSettingValue(ExecutionProviderService.Parse(s.ExecutionProvider)),
            Write = (s, v, _) => s with { ExecutionProvider = v },
            Save = (s, host) => Via(host.SelectAcceleration, s.ExecutionProvider),
            Effect = (_, host) =>
            {
                var gpu = host.Acceleration();
                return $"This session started with {gpu.Requested}. Loaded runtime: {gpu.Loaded}.";
            },
            NeedsRestart = (s, host) => host.Acceleration().NeedsRestart(s.ExecutionProvider)
        },
        new("summary_thinking", "Reasoning effort for chat and meeting notes", "Chat model menu")
        {
            About = "thinking level AI", Applies = "the next message",
            Live = (s, _) => [.. Efforts(s).Select(effort => new ChatSettingChoice(effort, ReasoningEffortPolicy.Label(effort)))],
            Read = (s, _) => s.MeetingSummaryReasoningEffort is { Length: > 0 } effort ? effort : "default",
            Write = (s, v, _) => s with { MeetingSummaryReasoningEffort = v },
            Effect = (s, _) => MeetingSummaryModels.Effort(s) ?? "The current AI model has no reasoning levels to choose."
        }
    ];

    /// <summary>The 37 that chat changes itself come first, so an ordinary search still finds them first.</summary>
    public static IReadOnlyList<ChatSettingEntry> All { get; } = [.. Direct, .. ChatProtectedSettingEntries.All];

    // ── Shapes ──────────────────────────────────────────────────────────────────────────────────

    private static ChatSettingEntry Number(string id, string label, string page, (int Min, int Max, string Unit) range,
        Func<MuesliSettings, int> read, Func<MuesliSettings, int, MuesliSettings> write) => new(id, label, page)
    {
        Range = range, Read = (s, _) => read(s).ToString(CultureInfo.InvariantCulture),
        Write = (s, v, _) => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= range.Min && number <= range.Max
            ? write(s, number) : ChatSettingChange.Refuse($"Use a whole number from {range.Min} to {range.Max}.")
    };

    private static ChatSettingEntry Microphone(string id, string label, string page, Func<MuesliSettings, string?> read, Func<MuesliSettings, string?, MuesliSettings> write) => new(id, label, page)
    {
        About = "mic input device audio",
        Live = (_, host) =>
        [
            new(MicrophoneChoices.Automatic, "Windows default microphone"),
            .. host.Microphones().Where(name => MicrophoneChoices.Normalize(name) is not null).GroupBy(name => name.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(group => new ChatSettingChoice(group.Key, Problem: group.Count() == 1 ? null
                    : "More than one connected microphone has this name. Ask the user which one they mean and to rename or unplug the other in Windows sound settings."))
        ],
        Read = (s, _) => MicrophoneChoices.PickerRow(read(s)),
        Write = (s, v, _) => write(s, MicrophoneChoices.Normalize(v)),
        Summary = s => MicrophoneChoices.Normalize(read(s)) is null ? MicrophoneChoices.Automatic : "a chosen microphone",
        Effect = (s, host) => MicrophoneChoices.Normalize(read(s)) is { } saved && !host.Microphones().Contains(saved, StringComparer.OrdinalIgnoreCase)
            ? "Saved, but this microphone is not connected." : null
    };

    // Match the Models page. A valid verification stamp may outlive the start of deletion.
    private static string? ModelProblem(TranscriptionModelDefinition model, ChatSettingsHost host)
    {
        if (!host.IsModelReady(model)) return NotDownloaded;
        return host.ModelStatus?.Invoke(model) switch
        {
            null or TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected => null,
            TranscriptionModelStatus.RuntimeUnavailable => "The speech recognition runtime is unavailable.",
            TranscriptionModelStatus.Missing => NotDownloaded,
            TranscriptionModelStatus.Downloading or TranscriptionModelStatus.Verifying => "This model is busy. Check Models and try again when it is ready.",
            _ => "This model needs attention in Models before it can be selected."
        };
    }

    private static ChatSettingEntry TranscriptionModel(string id, string label, string page, bool forMeetings,
        Func<MuesliSettings, string> read, Func<MuesliSettings, string, MuesliSettings> write) => new(id, label, page)
    {
        // TinyASR has a model for nearly every language, too many for a small local model. Its ids name the language.
        Live = (_, host) => [.. TranscriptionModelCatalog.Models.Select(model => new ChatSettingChoice(
            model.Id, model.DisplayName, ModelProblem(model, host), model.Kind == NativeAsrModelKind.TinyAsr ? "TinyASR (downloaded by language)" : null))],
        Read = (s, _) => read(s),
        Write = (s, v, _) => write(s, v),
        Save = (s, host) =>
        {
            host.SelectTranscriptionModel?.Invoke(read(s), forMeetings);
            return host.SelectTranscriptionModel is not null;
        }
    };

    private static bool Via(Action<string>? select, string value)
    {
        select?.Invoke(value);
        return select is not null;
    }

    // ── Rules ───────────────────────────────────────────────────────────────────────────────────

    private static string Hex(MuesliSettings settings) => settings.RecordingColorHex.Trim().TrimStart('#').ToLowerInvariant();

    internal static string? ModelProblem(string id, ChatSettingsHost host) =>
        TranscriptionModelCatalog.TryGet(id, out var model) ? ModelProblem(model, host) : NotDownloaded;

    /// <summary>
    /// Which model writes the next meeting's live captions and saved transcript, which depends on both settings.
    /// A streaming model writes both and the meeting model fills the gaps it leaves. Without one that works, the
    /// meeting model writes both. No meeting starts without the meeting model.
    /// </summary>
    private static string MeetingTranscript(MuesliSettings settings, ChatSettingsHost host)
    {
        var streaming = StreamingModelCatalog.Get(settings.LiveMeetingModelId);
        var streamingReady = streaming is not null && host.IsLiveModelReady(streaming);
        var problem = ModelProblem(settings.FinalMeetingModelId, host);
        if (problem == NotDownloaded)
            return $"Meetings cannot start: meeting_model is not downloaded. The user can download it in Models.{(streaming is null || streamingReady ? "" : $" {streaming.DisplayName} is not downloaded either.")}";
        if (problem is not null) return $"Meeting model unavailable. {problem}";
        // Short, so that two settings still fit one answer from a small local model.
        const string writes = "writes captions and the final transcript";
        var meeting = TranscriptionModelCatalog.Get(settings.FinalMeetingModelId).DisplayName;
        return streaming is null ? $"{meeting} {writes}."
            : streamingReady ? $"{streaming.DisplayName} {writes}. {meeting} fills gaps."
            : $"{streaming.DisplayName} is not downloaded (the user can do that in Models), so {meeting} {writes}.";
    }

    private static string? HostedSkip(MuesliSettings settings) => DictationProviders.IsHosted(settings.DictationProvider)
        ? $"On for meetings. Dictation skips it because {DictationProviders.Label(settings.DictationProvider)} transcribes it." : null;

    private static IReadOnlyList<string> Efforts(MuesliSettings settings) =>
        MeetingSummaryModels.Effort(settings) is null ? [] : ReasoningEffortPolicy.SelectableEfforts(MeetingSummaryModels.PolicyModel(settings));

    private static bool Muted(MuesliSettings settings, string app) => settings.MutedMeetingDetectionApps.Contains(app, StringComparer.OrdinalIgnoreCase);

    private static ChatSettingChange MuteApp(MuesliSettings settings, string value, ChatSettingsHost host)
    {
        if (value.Split('=', StringSplitOptions.TrimEntries) is not [var name, var state] || !bool.TryParse(state, out var mute))
            return ChatSettingChange.Refuse("Use <app>=true or <app>=false.");
        if (MeetingDetectionApps.All.FirstOrDefault(app => Same(app.Id, name) || Same(app.Name, name)) is not { } found)
            return ChatSettingChange.Refuse("Muesli cannot mute that app. Use one of the listed apps.");
        if (mute == Muted(settings, found.Id)) return settings;
        // Ids this version does not know stay saved.
        var others = settings.MutedMeetingDetectionApps.Where(id => !Same(id, found.Id));
        return settings with { MutedMeetingDetectionApps = mute ? [.. others, found.Id] : [.. others] };
    }

    private static IEnumerable<TranscriptionModelDefinition> LanguageModels => TranscriptionModelCatalog.Models.Where(ModelLanguageSupport.IsSelectable);

    private static string Language(MuesliSettings settings, TranscriptionModelDefinition model) =>
        ModelLanguageSupport.Normalize(model, settings.ModelLanguages.FirstOrDefault(pair => Same(pair.Key, model.Id)).Value ?? model.Language);

    private static ChatSettingChange SetLanguage(MuesliSettings settings, string value, ChatSettingsHost host)
    {
        if (value.Split('=', StringSplitOptions.TrimEntries) is not [var id, var language])
            return ChatSettingChange.Refuse("Say which model: <model id>=<language code>.");
        if (TranscriptionModelCatalog.Models.FirstOrDefault(item => Same(item.Id, id) || Same(item.DisplayName, id)) is not { } model)
            return ChatSettingChange.Refuse("Unknown model. Use one of the listed model ids.");
        var options = ModelLanguageSupport.OptionsFor(model);
        // Every other TinyASR language is a model of its own.
        if (model.Kind == NativeAsrModelKind.TinyAsr && !options.Any(option => Same(option.Code, language) || Same(option.Label, language)) &&
            ModelLanguageSupport.TinyAsrLanguages.FirstOrDefault(item => Same(item.Code, language) || Same(item.Label, language)) is { } other)
            return ChatSettingChange.Refuse($"TinyASR uses {other.ModelId} for {other.Label}. Choose it as dictation_model or meeting_model.");
        if (options.Count < 2) return ChatSettingChange.Refuse($"{model.DisplayName} has no language choice: {options[0].Label}.");
        if (options.FirstOrDefault(option => Same(option.Code, language) || Same(option.Label, language)) is not { } chosen)
            return ChatSettingChange.Refuse($"{model.DisplayName} supports: {string.Join(", ", options.Select(option => option.Code))}.");
        if (Language(settings, model) == chosen.Code) return settings;
        return settings with { ModelLanguages = new Dictionary<string, string>(settings.ModelLanguages, StringComparer.OrdinalIgnoreCase) { [model.Id] = chosen.Code } };
    }

    /// <summary>Built-in templates by name and the user's own by id. Names that clash cannot be told apart once saved.</summary>
    private static IReadOnlyList<ChatSettingChoice> Templates(ChatSettingsHost host)
    {
        var custom = host.Templates().Where(template => template.Name.Trim().Length > 0).ToList();
        var names = MeetingSummaryService.BuiltInTemplateNames.Concat(custom.Select(template => MeetingSummaryService.NormalizeTemplateName(template.Name)))
            .ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
        string? Clash(string name) => names[MeetingSummaryService.NormalizeTemplateName(name)].Count() == 1 ? null
            : "Another template has the same name. The user can rename one in Meeting templates.";
        return
        [
            .. MeetingSummaryService.BuiltInTemplateNames.Select(name => new ChatSettingChoice(name, Problem: Clash(name))),
            .. custom.Select(template => new ChatSettingChoice(template.Id, template.Name.Trim(),
                template.Prompt.Trim().Length == 0 ? "This template has no instructions yet." : Clash(template.Name)))
        ];
    }

    private static string? SavedTemplate(MuesliSettings settings, ChatSettingsHost host) =>
        host.Templates().FirstOrDefault(template => Same(template.Name.Trim(), settings.MeetingSummaryTemplate.Trim()))?.Id
        ?? (MeetingSummaryService.IsBuiltInTemplate(settings.MeetingSummaryTemplate) ? MeetingSummaryService.NormalizeTemplateName(settings.MeetingSummaryTemplate) : null);

    private static bool Same(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);

    // ── Shortcuts ───────────────────────────────────────────────────────────────────────────────

    /// <summary>Taking these from every app would break copying, switching or closing windows.</summary>
    private static readonly HashSet<string> Reserved =
        ["Ctrl+C", "Ctrl+V", "Ctrl+X", "Ctrl+Z", "Ctrl+Y", "Ctrl+A", "Ctrl+S", "Alt+Tab", "Alt+F4", "Ctrl+Alt+Delete", "Win+L"];

    private static string Gesture(string? saved)
    {
        try { return HotkeyGestureParser.Parse(saved).DisplayName; }
        catch (InvalidOperationException) { return saved!.Trim(); }
    }

    private static bool SameGesture(string value, string? saved) => value.Length > 0 && Same(Gesture(value), Gesture(saved));

    /// <summary>Why no shortcut may use these keys, or null when one may.</summary>
    private static string? GestureProblem(string value, ChatSettingsHost host)
    {
        // The parser reads blank as F8; here it is a mistake.
        if (value.Trim().Length == 0) return "Name the keys, such as Ctrl+Shift+D.";
        HotkeyGesture gesture;
        try { gesture = HotkeyGestureParser.Parse(value); }
        catch (InvalidOperationException) { return "Muesli does not support those keys. Use a form such as Ctrl+Shift+D, F8 or Right Ctrl."; }
        if (HotkeyGestureParser.IsEscape(gesture.VirtualKey)) return "Escape is reserved for cancelling dictation.";
        // Without Ctrl, Alt or Win, only function keys, right-side modifiers, Caps Lock, Scroll Lock, Pause, Insert and Menu leave typing alone.
        if (gesture.Modifiers is HotkeyModifiers.None or HotkeyModifiers.Shift && !HotkeyGestureParser.IsModifierOnly(gesture)
            && gesture.VirtualKey is not (>= 0x70 and <= 0x87 or 0x14 or 0x91 or 0x13 or 0x2D or 0x5D))
            return $"{gesture.DisplayName} is needed for typing. Add Ctrl, Alt or Win, or use a function key.";
        if (Reserved.Contains(gesture.DisplayName)) return $"{gesture.DisplayName} is a standard Windows shortcut. Choose different keys.";
        return host.IsShortcutFree(gesture.DisplayName) ? null : $"Another app already uses {gesture.DisplayName}.";
    }

    private static ChatSettingChange DictationShortcut(MuesliSettings settings, string value, ChatSettingsHost host)
    {
        if (SameGesture(value, settings.Hotkey)) return settings;
        if (host.IsDictating()) return ChatSettingChange.Refuse("The shortcut is held down, or a dictation or voice command is in progress. Try again when it ends.");
        if (value.Length > 0 && MeetingRecordingShortcut.TakesMeetingShortcut(value, settings)) return ChatSettingChange.Refuse($"{Gesture(value)} is the meeting shortcut.");
        if (GestureProblem(value, host) is { } problem) return ChatSettingChange.Refuse(problem);
        if (DictationRecordingModes.Normalize(settings.DictationRecordingMode) == DictationRecordingModes.PressToToggle && !DictationRecordingModes.IsCombination(value))
            return ChatSettingChange.Refuse("Press to toggle needs a modifier and a key. Choose a combination, or ask the user whether to change recording_mode to push_to_talk first.");
        return settings with { Hotkey = Gesture(value) };
    }

    private static string? MeetingShortcutProblem(string value, MuesliSettings settings, ChatSettingsHost host) =>
        SameGesture(value, settings.Hotkey) ? $"{Gesture(value)} is the dictation shortcut."
            : GestureProblem(value, host) ?? MeetingRecordingShortcut.Problem(value, settings.Hotkey);
}
