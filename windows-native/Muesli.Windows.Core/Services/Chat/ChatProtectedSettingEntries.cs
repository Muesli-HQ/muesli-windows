using System.Text.RegularExpressions;
using static Muesli.Windows.Services.Chat.ChatSettingEntry;

namespace Muesli.Windows.Services.Chat;

/// <summary>What chat may do with a setting by itself.</summary>
internal enum ChatSettingAccess
{
    /// <summary>Change it when the user asks.</summary>
    Direct,
    /// <summary>Change it after the user approves that one change in a dialog on this PC.</summary>
    Confirm,
    /// <summary>Show the control. Only the user operates it.</summary>
    Native,
    /// <summary>Say whether a key is there, and show the control.</summary>
    Status
}

/// <summary>
/// What the user reads before approving one change. It is shown on this PC and never returned to a model, so it
/// may name a server or a folder. Two reviews are equal only when they promise exactly the same.
/// </summary>
public sealed record ChatSettingReview(string Title, string Message, string Approve);

/// <summary>Where the user finds a control.</summary>
/// <param name="Section">The Settings section to open, or <see cref="Timeline"/>.</param>
/// <param name="Control">The control's AutomationId.</param>
/// <param name="Provider">The notes provider whose rows contain the control. They are hidden for the other providers.</param>
public sealed record ChatSettingRoute(string Section, string Control, string? Provider = null)
{
    public const string General = "general";
    public const string Meetings = "meetings";
    public const string Timeline = "timeline";
}

/// <summary>
/// The 30 preferences chat cannot change by itself: 16 the user approves on this PC, 10 only the user changes, and
/// 4 keys chat only knows the presence of. Names, paths, server addresses and keys are never in a value here.
/// </summary>
internal static partial class ChatProtectedSettingEntries
{
    private const string TimelinePage = "Timeline";
    private const string NextUse = "the next Chat message and meeting notes";
    private const string Set = "set";
    private const string NotSet = "not set";
    private const string Hidden = "set in Settings";
    private const string ModelFormat = "The exact model id the provider uses, without spaces or an address.";

    public static IReadOnlyList<ChatSettingEntry> All { get; } =
    [
        // ── The user approves each change ───────────────────────────────────────────────────────

        Toggle("launch_at_sign_in", "Launch Muesli at Windows sign-in", ChatSettingEntries.General, s => s.StartAtLogin, (s, v) => s with { StartAtLogin = v }) with
        {
            Access = ChatSettingAccess.Confirm, About = "startup login autostart boot", Aliases = ["launch_at_login", "start_at_login"], Applies = "the next sign-in",
            Summary = _ => "Use get to ask Windows.",
            Actual = async (s, host, token) =>
            {
                if (host.Startup is not { } startup) return (s, NoStartup);
                return (s with { StartAtLogin = await startup.IsEnabledAsync(token) }, await startup.GetRestrictionAsync(token));
            },
            // Once Windows was asked, the change is finished or undone, never abandoned halfway.
            ApplyFirst = (s, host) => host.Startup!.SetEnabledAsync(s.StartAtLogin, CancellationToken.None),
            Review = (_, after, _, _) => Turn(after.StartAtLogin, "launch at sign-in", after.StartAtLogin
                ? "Windows will start Muesli each time you sign in to this PC. Starting does not record anything."
                : "Muesli will stay closed after you sign in, until you open it.")
        },
        Toggle("share_usage_analytics", "Share usage analytics", ChatSettingEntries.General, s => s.ShareUsageAnalytics, (s, v) => s with { ShareUsageAnalytics = v }) with
        {
            Access = ChatSettingAccess.Confirm, About = "telemetry tracking statistics anonymous privacy data",
            Review = (_, after, _, _) => Turn(after.ShareUsageAnalytics, "usage analytics", after.ShareUsageAnalytics
                ? "Muesli will send feature usage to TelemetryDeck over the internet, starting now. Audio and transcripts stay out of analytics."
                : "Muesli will stop sending feature usage to TelemetryDeck. Usage that was already sent is not deleted.")
        },
        new("dictation_provider", "Dictation provider", ChatSettingEntries.Dictation)
        {
            Access = ChatSettingAccess.Confirm, About = "speech recognition cloud hosted local transcription service audio", Applies = "the next dictation",
            Live = (s, host) => [.. DictationProviders.All.Select(id => new ChatSettingChoice(id, DictationProviders.Label(id), DictationProblem(s with { DictationProvider = id }, host) ?? UnknownSpeechModel(s, id)))],
            Read = (s, _) => DictationProviders.Normalize(s.DictationProvider),
            Write = (s, v, _) => s with { DictationProvider = v },
            Effect = (s, host) => DictationProblem(s, host) is { } problem ? "Not ready. " + problem : null,
            DependsOn = DictationState,
            Review = (before, after, host, _) => new ChatSettingReview("Change who transcribes your dictation?", Paragraphs(
                $"{DictationProviders.Label(before.DictationProvider)} → {DictationProviders.Label(after.DictationProvider)}",
                DictationProviders.Disclosure(after.DictationProvider, ChatSettingEntries.ModelProblem(after.DictationModelId, host) is null),
                DictationProviders.IsHosted(after.DictationProvider) ? $"Model: {DictationModel(after)}. {DictationProviders.HostedTextNote(after.DictationProvider)}" : null,
                "This starts with your next dictation. Meetings are still transcribed on this PC. Your keys and the other providers' models stay saved."), "Change provider")
        },
        SpeechModel("openai_dictation_model", "OpenAI dictation model", DictationProviders.OpenAI,
            s => OpenAIRealtimeProtocol.NormalizeModel(s.OpenAIDictationModel), (s, v) => s with { OpenAIDictationModel = v }) with
        {
            Live = (s, host) => [.. OpenAIRealtimeProtocol.ModelPresets.Select(model => new ChatSettingChoice(model, null, DictationProblem(s with { DictationProvider = DictationProviders.OpenAI }, host)))]
        },
        SpeechModel("openrouter_dictation_model", "OpenRouter dictation model", DictationProviders.OpenRouter,
            s => OpenRouterTranscriptionClient.NormalizeModel(s.OpenRouterDictationModel), (s, v) => s with { OpenRouterDictationModel = v }) with
        {
            Format = $"One of: {string.Join(", ", OpenRouterTranscriptionClient.KnownModels)}. The user can enter another model in Settings > Dictation.",
            Write = (s, v, host) =>
            {
                if (v == s.OpenRouterDictationModel.Trim()) return s;
                // The catalog is online, and a name proves nothing. A chat model saved here would only fail once somebody dictates.
                if (!OpenRouterTranscriptionClient.KnownModels.Contains(v))
                    return ChatSettingChange.Refuse("Muesli does not know that as an OpenRouter speech-to-text model. The user can enter it in Settings > Dictation.");
                var after = s with { OpenRouterDictationModel = v };
                return DictationProblem(after with { DictationProvider = DictationProviders.OpenRouter }, host) is { } problem ? ChatSettingChange.Missing(problem) : after;
            }
        },
        new("summary_provider", "AI provider for meeting notes and Chat", ChatSettingEntries.Meetings)
        {
            Access = ChatSettingAccess.Confirm, Aliases = ["summary_source"], Applies = NextUse,
            About = "summary service cloud local llm " + string.Join(' ', SummaryProviderDisclosure.Available.Select(info => info.DisplayName)),
            Live = (s, host) => [.. SummaryProviderDisclosure.Available.Select(info => new ChatSettingChoice(info.Id, info.DisplayName, SummaryProblem(s, info.Id, host) ?? UnknownModel(s, info.Id)))],
            Read = (s, _) => SummaryProviderDisclosure.For(s.MeetingSummaryProvider).Id,
            Write = (s, v, _) => s with { MeetingSummaryProvider = v },
            Effect = (s, host) => SummaryProblem(s, SummaryProviderDisclosure.For(s.MeetingSummaryProvider).Id, host) is { } problem ? "Not ready. " + problem : null,
            DependsOn = SummaryState,
            Verify = (after, host, token) => InspectAsync(after, SummaryProviderDisclosure.For(after.MeetingSummaryProvider).Id, host, token),
            Review = SummaryProviderReview
        },
        SummaryModel("summary_anthropic_model", SummaryProviderDisclosure.Anthropic, s => AnthropicMessagesClient.NormalizeModel(s.AnthropicModel), (s, v) => s with { AnthropicModel = v },
            [.. AnthropicMessagesClient.Models.Select(model => (model.Id, model.Label))]),
        SummaryModel("summary_chatgpt_model", SummaryProviderDisclosure.ChatGpt, s => ChatGptResponsesClient.NormalizeModel(s.ChatGptModel), (s, v) => s with { ChatGptModel = v },
            [.. ChatGptResponsesClient.Models.Select(model => (model.Id, model.Label))]),
        SummaryModel("summary_claude_code_model", SummaryProviderDisclosure.ClaudeCode, s => s.ClaudeCodeModel.Trim() is { Length: > 0 } model ? model : ClaudeDefault,
            (s, v) => s with { ClaudeCodeModel = v == ClaudeDefault ? "" : v },
            [.. ClaudeCodeSummarizer.Models.Select(model => (model.Id.Length == 0 ? ClaudeDefault : model.Id, model.Label))]),
        SummaryModel("summary_custom_model", SummaryProviderDisclosure.CustomLlm, s => s.CustomLlmModel.Trim(), (s, v) => s with { CustomLlmModel = v }),
        SummaryModel("summary_lmstudio_model", SummaryProviderDisclosure.LmStudio, s => s.LmStudioModel.Trim(), (s, v) => s with { LmStudioModel = v }),
        SummaryModel("summary_ollama_model", SummaryProviderDisclosure.Ollama, s => s.OllamaModel.Trim(), (s, v) => s with { OllamaModel = v }),
        SummaryModel("summary_openai_model", SummaryProviderDisclosure.OpenAI, s => Model(s, SummaryProviderDisclosure.OpenAI), (s, v) => s with { OpenAIModel = v }, Known(SummaryProviderDisclosure.OpenAI)) with { Elsewhere = OtherModel },
        SummaryModel("summary_openrouter_model", SummaryProviderDisclosure.OpenRouter, s => Model(s, SummaryProviderDisclosure.OpenRouter), (s, v) => s with { OpenRouterModel = v }, Known(SummaryProviderDisclosure.OpenRouter)) with { Elsewhere = OtherModel },
        new("export_content", "What automatic export writes", ChatSettingEntries.Meetings)
        {
            Access = ChatSettingAccess.Confirm, About = "meeting files notes transcript", Applies = "the next meeting",
            Fixed = [new("notes", "Notes only"), new("transcript", "Transcript only"), new("full-meeting", "Notes and transcript")],
            Read = (s, _) => ExportContent(s),
            Write = (s, v, _) => s with { AutoExportMarkdownContent = v },
            Effect = (s, _) => s.AutoExportMarkdownEnabled ? null : "Saved. Automatic export is off, and only the user can turn it on in Settings.",
            DependsOn = s => (s.AutoExportMarkdownEnabled, s.AutoExportMarkdownDirectory, AutoExportFileFormats.Resolve(s)),
            Review = (before, after, _, _) => new ChatSettingReview("Change what automatic export writes?", Paragraphs(
                $"{ExportLabel(ExportContent(before))} → {ExportLabel(ExportContent(after))}",
                ExportContent(after) == "notes" ? "Exported files will contain the meeting notes, without the transcript."
                    : ExportContent(after) == "transcript" ? "Exported files will contain the full transcript of what was said, without the notes."
                    : "Exported files will contain the notes and the full transcript of what was said.",
                !after.AutoExportMarkdownEnabled ? "Automatic export is off and stays off, so nothing is written until you turn it on in Settings."
                    : after.AutoExportMarkdownDirectory.Trim() is { Length: > 0 } folder ? $"Files go to {folder}. If that folder is synced or shared, so are they."
                    : "No export folder is chosen yet, so nothing is written until you choose one in Settings.",
                "This starts with your next meeting. Files that were already exported do not change."), "Change export")
        },
        new("recording_policy", "Keep meeting recordings", ChatSettingEntries.Meetings)
        {
            Access = ChatSettingAccess.Confirm, About = "save audio retention files", Applies = "the next meeting",
            Fixed = [new(MeetingRecordingSavePolicies.Never, "Never"), new(MeetingRecordingSavePolicies.Prompt, "Ask every time"), new(MeetingRecordingSavePolicies.Always, "Always")],
            Read = (s, _) => MeetingRecordingSavePolicies.Resolve(s),
            // The older switch follows, as in Settings.
            Write = (s, v, _) => v == MeetingRecordingSavePolicies.Resolve(s) ? s : s with { MeetingRecordingSavePolicy = v, SaveMeetingRecordings = v != MeetingRecordingSavePolicies.Never },
            Review = (before, after, _, _) => new ChatSettingReview("Change whether meeting audio is kept?", Paragraphs(
                $"{PolicyLabel(before)} → {PolicyLabel(after)}",
                MeetingRecordingSavePolicies.Resolve(after) switch
                {
                    MeetingRecordingSavePolicies.Never => "The audio of future meetings is not kept. Their transcripts and notes are.",
                    MeetingRecordingSavePolicies.Prompt => "After each meeting Muesli asks you whether to keep its audio on this PC.",
                    _ => "Muesli keeps the audio of every future meeting on this PC until you delete it."
                },
                "This starts with your next meeting. A meeting that is recording now keeps the current choice. If Muesli later recovers an interrupted recording, the new choice applies to it.",
                "Recordings you already have are not deleted."), "Change")
        },

        // ── Only the user changes these ─────────────────────────────────────────────────────────

        Native("user_name", "Your name", ChatSettingEntries.General, new(ChatSettingRoute.General, "SettingsUserName"), "display greeting", s => IsSet(s.UserName)),
        Native("auto_export_meetings", "Automatic meeting export", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "AutoExportMarkdownToggle"), "save files markdown pdf",
            s => s.AutoExportMarkdownEnabled ? "true" : "false"),
        Native("claude_code_program", "Claude Code program", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "ClaudeCodePathBox", SummaryProviderDisclosure.ClaudeCode), "executable path cli",
            s => s.ClaudeCodeExecutablePath.Trim().Length > 0 ? Set : "found automatically"),
        Native("custom_llm_server", "Custom AI server address", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "CustomLlmEndpointBox", SummaryProviderDisclosure.CustomLlm), "endpoint url http",
            s => Server(s.CustomLlmEndpoint)) with { Aliases = ["custom_llm_url"] },
        Native("export_folder", "Automatic export folder", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "AutoExportMarkdownDirectory"), "directory path location destination files", s => IsSet(s.AutoExportMarkdownDirectory)),
        Native("lmstudio_server", "LM Studio server address", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "LmStudioEndpointBox", SummaryProviderDisclosure.LmStudio), "endpoint url", s => Server(s.LmStudioEndpoint)),
        Native("ollama_server", "Ollama server address", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "OllamaEndpointBox", SummaryProviderDisclosure.Ollama), "endpoint url", s => Server(s.OllamaEndpoint)),
        Native("meeting_hook_program", "Post-meeting program", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "PostMeetingHookPath"), "script executable path automation", s => IsSet(s.PostMeetingHookExecutablePath)),
        Native("meeting_hook", "Run a program after meeting notes", ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, "PostMeetingHookToggle"), "script automation enable", s => s.PostMeetingHookEnabled ? "true" : "false"),
        Native("private_mode", "Privacy mode", TimelinePage, new(ChatSettingRoute.Timeline, "PrivacyModeToggle"), "private dictation history incognito", s => s.PrivateMode ? "true" : "false") with
        {
            Effect = (s, _) => s.PrivateMode ? "On. New dictations are pasted but not saved to history." : "Off. New dictations are saved to history on this PC."
        },

        // ── Only whether a key is there ─────────────────────────────────────────────────────────

        Key("openai_api_key", "OpenAI API key", "OpenAIApiKeyBox", SummaryProviderDisclosure.OpenAI, SummaryProviderReadiness.OpenAIKeyVariable, s => s.ResolvedOpenAIApiKey, forDictation: true),
        Key("openrouter_api_key", "OpenRouter API key", "OpenRouterApiKeyBox", SummaryProviderDisclosure.OpenRouter, SummaryProviderReadiness.OpenRouterKeyVariable, s => s.ResolvedOpenRouterApiKey, forDictation: true),
        Key("anthropic_api_key", "Anthropic API key", "AnthropicApiKeyBox", SummaryProviderDisclosure.Anthropic, SummaryProviderReadiness.AnthropicKeyVariable, s => s.ResolvedAnthropicApiKey),
        Key("custom_llm_api_key", "Custom AI server key", "CustomLlmApiKeyBox", SummaryProviderDisclosure.CustomLlm, SummaryProviderReadiness.CustomKeyVariable, s => s.ResolvedCustomLlmApiKey) with
        {
            Effect = (_, _) => "Optional. Many local servers need no key."
        }
    ];

    // ── Shapes ──────────────────────────────────────────────────────────────────────────────────

    private static ChatSettingEntry Native(string id, string label, string page, ChatSettingRoute route, string about, Func<MuesliSettings, string> read) => new(id, label, page)
    {
        Access = ChatSettingAccess.Native, Route = route, About = about, Read = (s, _) => read(s),
        Write = (_, _, _) => ChatSettingChange.Refuse("Only the user can change this.")
    };

    private static ChatSettingEntry Key(string id, string label, string control, string provider, string variable, Func<MuesliSettings, string> saved, bool forDictation = false) =>
        Native(id, label, ChatSettingEntries.Meetings, new(ChatSettingRoute.Meetings, control, provider), "credential secret token account", _ => "") with
        {
            Access = ChatSettingAccess.Status,
            Read = (s, host) => saved(s).Trim().Length > 0 || host.HasEnvironmentKey(variable) ? "configured" : "missing",
            // Dictation reads the saved key only.
            Effect = (s, host) => forDictation && saved(s).Trim().Length == 0 && host.HasEnvironmentKey(variable)
                ? "Chat and meeting notes use a key from this PC's environment. Dictation needs one saved in Settings." : null
        };

    private static ChatSettingEntry SpeechModel(string id, string label, string provider, Func<MuesliSettings, string> read, Func<MuesliSettings, string, MuesliSettings> write) =>
        new(id, label, ChatSettingEntries.Dictation)
        {
            Access = ChatSettingAccess.Confirm, About = "speech recognition cloud transcription audio", Applies = "the next dictation",
            Read = (s, _) => Shown(read(s)),
            Write = (s, v, _) => v == read(s) ? s : write(s, v),
            Effect = (s, _) => DictationProviders.Normalize(s.DictationProvider) == provider ? null
                : $"Saved, but not in use: {DictationProviders.Label(s.DictationProvider)} transcribes dictation.",
            DependsOn = DictationState,
            Review = (before, after, _, _) => new($"Change the {DictationProviders.Label(provider)} dictation model?", Paragraphs(
                $"{Shown(read(before))} → {Shown(read(after))}",
                DictationProviders.Normalize(after.DictationProvider) == provider
                    ? $"{DictationProviders.Label(provider)} transcribes your dictation now, so your next dictation's audio is sent to it for this model."
                    : $"{DictationProviders.Label(after.DictationProvider)} transcribes your dictation now and that does not change. This model is used only if you switch to {DictationProviders.Label(provider)}.",
                "Your keys and the other providers' models stay as they are."), "Change model")
        };

    private const string OtherModel = "The user can enter another model in Settings > Meetings.";

    private static IReadOnlyList<(string Id, string? Label)> Known(string provider) => [.. MeetingSummaryModels.KnownModels(provider)!.Select(id => (id, (string?)null))];

    /// <param name="models">The models this build knows, or null for a server on this PC that is asked for its own.</param>
    private static ChatSettingEntry SummaryModel(string id, string provider, Func<MuesliSettings, string> read, Func<MuesliSettings, string, MuesliSettings> write,
        IReadOnlyList<(string Id, string? Label)>? models = null)
    {
        var name = SummaryProviderDisclosure.For(provider).DisplayName;
        return new ChatSettingEntry(id, $"{name} model for notes and Chat", ChatSettingEntries.Meetings)
        {
            Access = ChatSettingAccess.Confirm, About = "AI llm summary", Applies = NextUse,
            Live = models is null ? null : (s, host) => [.. models.Select(model => new ChatSettingChoice(model.Id, model.Label, SummaryProblem(s, provider, host)))],
            Format = models is null ? ModelFormat : null,
            Read = (s, _) => Shown(read(s)),
            Write = (s, v, host) =>
            {
                if (v == read(s)) return s;
                if (!IsModelId(v)) return ChatSettingChange.Refuse(ModelFormat);
                var after = write(s, v);
                return SummaryProblem(after, provider, host) is { } problem ? ChatSettingChange.Missing(problem) : after;
            },
            Effect = (s, _) => MeetingSummaryModels.Provider(s) == provider ? null
                : $"Saved, but not in use: the provider is {SummaryProviderDisclosure.For(s.MeetingSummaryProvider).DisplayName}.",
            DependsOn = SummaryState,
            Verify = (after, host, token) => InspectAsync(after, provider, host, token),
            Review = (before, after, _, model) =>
            {
                var current = MeetingSummaryModels.Provider(after) == provider;
                return new ChatSettingReview($"Change the {name} model?", Paragraphs(
                    $"{Shown(read(before))} → {Shown(read(after))}",
                    current ? "Chat and meeting notes share this model."
                        : $"{SummaryProviderDisclosure.For(after.MeetingSummaryProvider).DisplayName} writes your notes and Chat answers now, and that does not change. This model is used only if you switch to {name}. {name} then does this:",
                    Destination(after, provider, model),
                    current ? Timing(before) : null,
                    "The other providers, their models and your keys stay as they are."), "Change model");
            }
        };
    }

    // ── What the user reads ─────────────────────────────────────────────────────────────────────

    private static ChatSettingReview SummaryProviderReview(MuesliSettings before, MuesliSettings after, ChatSettingsHost host, ChatModelCheck check)
    {
        var provider = SummaryProviderDisclosure.For(after.MeetingSummaryProvider);
        var model = Shown(Model(after, provider.Id));
        return new ChatSettingReview("Change the AI provider for meeting notes and Chat?", Paragraphs(
            $"{SummaryProviderDisclosure.For(before.MeetingSummaryProvider).DisplayName} → {provider.DisplayName}{(model == NotSet ? "" : $", model {model}")}",
            Destination(after, provider.Id, check), Timing(before),
            "The other providers, their models and your keys stay saved. Notes that are already written do not change."), "Change provider");
    }

    private static string Destination(MuesliSettings settings, string provider, ChatModelCheck model)
    {
        var text = SummaryProviderDisclosure.DisclosureFor(provider, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint, settings.OllamaModel, model.Cloud);
        if (provider == SummaryProviderDisclosure.Local) return text + " It cannot answer in Chat, so Chat needs another provider before it can reply again.";
        if (Address(settings, provider) is { } address) text += $" Server: {address}.";
        return text + " Chat sends your messages there too, with the files, meetings and dictations an answer uses.";
    }

    private static string Timing(MuesliSettings before) =>
        $"An answer that is being written now stays with {SummaryProviderDisclosure.For(before.MeetingSummaryProvider).DisplayName}. The change starts with your next Chat message and the next meeting notes.";

    private static ChatSettingReview Turn(bool on, string what, string message) => new($"Turn {(on ? "on" : "off")} {what}?", message, on ? "Turn on" : "Turn off");

    private static string Paragraphs(params string?[] parts) => string.Join("\n\n", parts.Where(part => part is not null));

    // ── Rules ───────────────────────────────────────────────────────────────────────────────────

    internal const string NoStartup = "Launch at sign-in isn't available in this build.";
    private const string ClaudeDefault = "default";

    /// <summary>Why dictation could not start with these settings, or null.</summary>
    private static string? DictationProblem(MuesliSettings settings, ChatSettingsHost host) => DictationProviders.IsHosted(settings.DictationProvider)
        ? HostedDictationSessions.BlockingMessage(settings)
        : ChatSettingEntries.ModelProblem(settings.DictationModelId, host) is { } problem ? "The local dictation model is not ready. " + problem : null;

    /// <summary>Why notes and Chat could not use this provider with these settings, or null. Nothing is contacted.</summary>
    private static string? SummaryProblem(MuesliSettings settings, string provider, ChatSettingsHost host)
    {
        if (provider == SummaryProviderDisclosure.Local) return null;
        if (LocalChatToolTransport.SupportsProvider(provider))
        {
            if (Address(settings, provider) is null) return "The server address in Settings is not valid. The user can correct it there.";
            if (Model(settings, provider).Length == 0) return "No model is chosen for this provider yet.";
        }
        if (host.IsProviderReady(settings, provider)) return null;
        return provider switch
        {
            SummaryProviderDisclosure.ChatGpt => "The user is not signed in to ChatGPT. They can sign in under Settings > Meetings.",
            SummaryProviderDisclosure.ClaudeCode => "Claude Code was not found on this PC.",
            SummaryProviderDisclosure.OpenAI or SummaryProviderDisclosure.OpenRouter or SummaryProviderDisclosure.Anthropic => "No API key is saved for this provider. The user can add one under Settings > Meetings.",
            _ => "This provider is not set up yet. The user can finish it under Settings > Meetings."
        };
    }

    /// <summary>
    /// Why chat may not switch to a provider with the model saved for it, or null. The user may have typed that
    /// model themselves, but only asking the provider would show that it exists and fits, and that is not done here.
    /// </summary>
    private static string? UnknownModel(MuesliSettings settings, string provider) => MeetingSummaryModels.KnownModels(provider) is { } known && !known.Contains(Model(settings, provider))
        ? "Muesli does not know the model saved for this provider and cannot check it. The user can switch in Settings > Meetings, or choose a known model first." : null;

    private static string? UnknownSpeechModel(MuesliSettings settings, string provider) => provider switch
    {
        DictationProviders.OpenAI => OpenAIRealtimeProtocol.ModelPresets.Contains(OpenAIRealtimeProtocol.NormalizeModel(settings.OpenAIDictationModel)),
        DictationProviders.OpenRouter => OpenRouterTranscriptionClient.KnownModels.Contains(OpenRouterTranscriptionClient.NormalizeModel(settings.OpenRouterDictationModel)),
        _ => true
    } ? null : "Muesli does not know the model saved for this provider as a speech-to-text model. The user can switch in Settings > Dictation, or choose a known model first.";

    private static Task<ChatModelCheck> InspectAsync(MuesliSettings after, string provider, ChatSettingsHost host, CancellationToken cancellationToken) =>
        !LocalChatToolTransport.SupportsProvider(provider) ? Task.FromResult(new ChatModelCheck())
        : host.InspectModel is { } inspect ? inspect(after, provider, cancellationToken)
        : Task.FromResult(new ChatModelCheck("Muesli cannot check the models of this server right now. " + ChatModelDiscovery.Elsewhere));

    private static object DictationState(MuesliSettings s) =>
        (s.DictationProvider, s.DictationModelId, s.OpenAIDictationModel, s.OpenRouterDictationModel, s.ResolvedOpenAIApiKey, s.ResolvedOpenRouterApiKey);

    private static object SummaryState(MuesliSettings s) => (
        (s.MeetingSummaryProvider, s.OllamaEndpoint, s.LmStudioEndpoint, s.CustomLlmEndpoint, s.ClaudeCodeExecutablePath),
        (s.AnthropicModel, s.ChatGptModel, s.ClaudeCodeModel, s.CustomLlmModel, s.LmStudioModel, s.OllamaModel, s.OpenAIModel, s.OpenRouterModel),
        (s.ResolvedAnthropicApiKey, s.ResolvedCustomLlmApiKey, s.ResolvedOpenAIApiKey, s.ResolvedOpenRouterApiKey));

    private static string Model(MuesliSettings settings, string provider) => MeetingSummaryModels.Model(settings with { MeetingSummaryProvider = provider });

    private static string DictationModel(MuesliSettings settings) => Shown(DictationProviders.Normalize(settings.DictationProvider) == DictationProviders.OpenAI
        ? OpenAIRealtimeProtocol.NormalizeModel(settings.OpenAIDictationModel) : settings.OpenRouterDictationModel.Trim());

    /// <summary>The host and port, without a name or password in the address. For the dialog only.</summary>
    private static string? Address(MuesliSettings settings, string provider)
    {
        if (!LocalChatToolTransport.SupportsProvider(provider)) return null;
        try { return LocalChatToolTransport.Endpoint(settings with { MeetingSummaryProvider = provider }).Authority; }
        catch (SummaryProviderException) { return null; }
    }

    private static string Server(string endpoint) => endpoint.Trim().Length == 0 ? NotSet : SummaryProviderDisclosure.IsLoopbackEndpoint(endpoint) ? "this PC" : "another machine";

    private static string IsSet(string value) => value.Trim().Length > 0 ? Set : NotSet;

    private static string ExportContent(MuesliSettings settings) => settings.AutoExportMarkdownContent is "transcript" or "full-meeting" ? settings.AutoExportMarkdownContent : "notes";

    private static string ExportLabel(string content) => content switch { "transcript" => "Transcript only", "full-meeting" => "Notes and transcript", _ => "Notes only" };

    private static string PolicyLabel(MuesliSettings settings) => MeetingRecordingSavePolicies.Resolve(settings) switch
    {
        MeetingRecordingSavePolicies.Never => "Never", MeetingRecordingSavePolicies.Prompt => "Ask every time", _ => "Always"
    };

    /// <summary>A model id as it is, but not whatever else was typed into that field: a path, an address or a key.</summary>
    private static string Shown(string model) => model.Length == 0 ? NotSet : IsModelId(model) ? model : Hidden;

    internal static bool IsModelId(string value) => ModelId().IsMatch(value) && !NotAModelId().IsMatch(value);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._:/@+\-\[\]]{0,127}\z")]
    private static partial Regex ModelId();

    // A drive, an address, a known key prefix, or a long run without the words a model name has.
    [GeneratedRegex(@"\A[A-Za-z]:/|://|\.\.|\A(?:\d{1,3}\.){3}\d|\Alocalhost\b|\A(?:sk|rk|gsk|hf|ghp|xai|pplx|key)[-_]|\AAIza|\AeyJ|\Abearer\b|[A-Za-z0-9]{32,}", RegexOptions.IgnoreCase)]
    private static partial Regex NotAModelId();
}
