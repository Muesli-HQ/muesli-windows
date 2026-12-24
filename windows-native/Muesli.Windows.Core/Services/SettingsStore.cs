using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace Muesli.Windows.Services;

public sealed class SettingsStore
{
    public const string OpenAISecretKey = "openai-api-key";
    public const string OpenRouterSecretKey = "openrouter-api-key";
    public const string CustomLlmSecretKey = "custom-llm-api-key";
    public const string AnthropicSecretKey = "anthropic-api-key";
    public const string GeminiSecretKey = "gemini-api-key";

    private readonly string _settingsPath;
    private readonly AtomicJsonFile _json;
    private readonly ISecretStore _secretStore;
    private bool _saveSuppressedToPreserveUnreadableOrFutureData;

    public SettingsStore(
        string? settingsPath = null,
        ISecretStore? secretStore = null,
        Action<string>? report = null)
    {
        _settingsPath = Path.GetFullPath(settingsPath ??
            Muesli.Windows.Core.Profiles.MuesliProfilePaths.Current().SettingsPath);
        _secretStore = secretStore ?? throw new ArgumentNullException(
            nameof(secretStore),
            "A platform secret-store adapter is required.");
        _json = new AtomicJsonFile(report);
    }

    public string? LastWarning { get; private set; }

    public MuesliSettings Load()
    {
        _saveSuppressedToPreserveUnreadableOrFutureData = false;
        var result = _json.Load(_settingsPath, new MuesliSettings());
        LastWarning = result.Warning;
        var settings = result.Value;
        if (settings.SchemaVersion > MuesliSettings.CurrentSchemaVersion)
        {
            _saveSuppressedToPreserveUnreadableOrFutureData = true;
            LastWarning =
                $"Settings schema {settings.SchemaVersion} is newer than this app supports. The file was left unchanged and settings changes will not be saved by this version.";
            return new MuesliSettings();
        }
        // Single normalization boundary: explicit JSON nulls, wrong-typed enum-like strings, invalid
        // colours/endpoints and null nested collections must never leak into the product object.
        settings = NormalizeAfterDeserialization(settings);
        var settingsMigrated = settings.SchemaVersion < MuesliSettings.CurrentSchemaVersion ||
                               !string.IsNullOrWhiteSpace(settings.LegacyTranscriptionModelIdForMigration) ||
                               !string.IsNullOrWhiteSpace(settings.LegacyAsrEngineForMigration) ||
                               !string.IsNullOrWhiteSpace(settings.LegacyModelProfileForMigration) ||
                               !string.IsNullOrWhiteSpace(settings.LegacyDictationModelProfileForMigration);
        var legacyModelId = ResolveLegacyModelId(settings);
        var migratedModelId = TranscriptionModelCatalog.NormalizeId(legacyModelId);
        settings = settings with
        {
            SchemaVersion = MuesliSettings.CurrentSchemaVersion,
            DictationModelId = NormalizePersistedModelId(
                settingsMigrated && !string.IsNullOrWhiteSpace(legacyModelId) ? migratedModelId : settings.DictationModelId),
            FinalMeetingModelId = NormalizePersistedModelId(
                settingsMigrated && !string.IsNullOrWhiteSpace(legacyModelId) ? migratedModelId : settings.FinalMeetingModelId),
            LiveMeetingModelId = NormalizeStreamingModelId(settings.LiveMeetingModelId),
            LiveTranscriptOwnership = NormalizeOwnership(settings.LiveTranscriptOwnership),
            PostMeetingHookExecutablePath = settings.PostMeetingHookExecutablePath?.Trim() ?? "",
            PostMeetingHookTranscriptPolicy = NormalizeHookTranscriptPolicy(settings.PostMeetingHookTranscriptPolicy),
            PostMeetingHookTimeoutSeconds = Math.Clamp(settings.PostMeetingHookTimeoutSeconds, 1, 600),
            PostMeetingHookMaxAttempts = Math.Clamp(settings.PostMeetingHookMaxAttempts, 1, 3),
            AutoExportMarkdownDirectory = settings.AutoExportMarkdownDirectory?.Trim() ?? "",
            AutoExportMarkdownContent = NormalizeAutoExportContent(settings.AutoExportMarkdownContent),
            ComputerUsePlannerProvider = NormalizeComputerUseProvider(settings.ComputerUsePlannerProvider),
            ComputerUsePlannerModel = settings.ComputerUsePlannerModel?.Trim() ?? "",
            ComputerUsePlannerTimeoutSeconds = Math.Clamp(settings.ComputerUsePlannerTimeoutSeconds, 5, 120),
            ComputerUsePerActionTimeoutSeconds = Math.Clamp(settings.ComputerUsePerActionTimeoutSeconds, 1, 30),
            ComputerUseMaximumActionCount = Math.Clamp(settings.ComputerUseMaximumActionCount, 1, 20),
            ComputerUseAllowedApplications = NormalizeDelimitedAllowlist(settings.ComputerUseAllowedApplications),
            ComputerUseAllowedBrowserDomains = NormalizeDelimitedAllowlist(settings.ComputerUseAllowedBrowserDomains),
            ComputerUseBrowserInterface = NormalizeComputerUseBrowserInterface(settings.ComputerUseBrowserInterface),
            ComputerUseBrowserEndpoint = NormalizeLoopbackEndpoint(settings.ComputerUseBrowserEndpoint),
            LegacyTranscriptionModelIdForMigration = null,
            LegacyAsrEngineForMigration = null,
            LegacyModelProfileForMigration = null,
            LegacyDictationModelProfileForMigration = null
        };
        var plaintextOpenAIKey = settings.PlaintextOpenAIApiKeyForMigration;
        var plaintextOpenRouterKey = settings.PlaintextOpenRouterApiKeyForMigration;
        try
        {
            var migrated = settingsMigrated;
            if (!string.IsNullOrWhiteSpace(settings.PlaintextOpenAIApiKeyForMigration))
            {
                _secretStore.Write(OpenAISecretKey, settings.PlaintextOpenAIApiKeyForMigration);
                migrated = true;
            }
            if (!string.IsNullOrWhiteSpace(settings.PlaintextOpenRouterApiKeyForMigration))
            {
                _secretStore.Write(OpenRouterSecretKey, settings.PlaintextOpenRouterApiKeyForMigration);
                migrated = true;
            }

            settings = settings with
            {
                PlaintextOpenAIApiKeyForMigration = null,
                PlaintextOpenRouterApiKeyForMigration = null,
                ResolvedOpenAIApiKey = _secretStore.Read(OpenAISecretKey) ?? "",
                ResolvedOpenRouterApiKey = _secretStore.Read(OpenRouterSecretKey) ?? "",
                ResolvedCustomLlmApiKey = _secretStore.Read(CustomLlmSecretKey) ?? "",
                ResolvedAnthropicApiKey = _secretStore.Read(AnthropicSecretKey) ?? "",
                ResolvedGeminiApiKey = _secretStore.Read(GeminiSecretKey) ?? ""
            };
            if (migrated)
            {
                SaveSanitized(settings, AtomicJsonSaveMode.PrivacySensitive);
            }
            return settings;
        }
        catch (Exception)
        {
            _saveSuppressedToPreserveUnreadableOrFutureData = true;
            LastWarning = "Secure provider-key migration could not be completed. Existing plaintext keys were left in place so migration can retry after restart, and were not logged.";
            return settings with
            {
                ResolvedOpenAIApiKey = plaintextOpenAIKey ?? "",
                ResolvedOpenRouterApiKey = plaintextOpenRouterKey ?? ""
            };
        }
    }

    /// <summary>
    /// Persists <paramref name="settings"/> and returns the normalized form that was written (without
    /// resolved secrets), or <c>null</c> when saving is suppressed to protect unreadable or newer data.
    /// </summary>
    public MuesliSettings? Save(MuesliSettings settings)
    {
        if (_saveSuppressedToPreserveUnreadableOrFutureData)
        {
            return null;
        }
        return SaveSanitized(settings, AtomicJsonSaveMode.Recoverable);
    }

    private MuesliSettings SaveSanitized(MuesliSettings settings, AtomicJsonSaveMode saveMode)
    {
        settings = NormalizeAfterDeserialization(settings);
        var sanitized = settings with
        {
            PlaintextOpenAIApiKeyForMigration = null,
            PlaintextOpenRouterApiKeyForMigration = null,
            LegacyTranscriptionModelIdForMigration = null,
            LegacyAsrEngineForMigration = null,
            LegacyModelProfileForMigration = null,
            LegacyDictationModelProfileForMigration = null,
            SchemaVersion = MuesliSettings.CurrentSchemaVersion,
            DictationModelId = NormalizePersistedModelId(settings.DictationModelId),
            FinalMeetingModelId = NormalizePersistedModelId(settings.FinalMeetingModelId),
            LiveMeetingModelId = NormalizeStreamingModelId(settings.LiveMeetingModelId),
            LiveTranscriptOwnership = NormalizeOwnership(settings.LiveTranscriptOwnership),
            PostMeetingHookExecutablePath = settings.PostMeetingHookExecutablePath?.Trim() ?? "",
            PostMeetingHookTranscriptPolicy = NormalizeHookTranscriptPolicy(settings.PostMeetingHookTranscriptPolicy),
            PostMeetingHookTimeoutSeconds = Math.Clamp(settings.PostMeetingHookTimeoutSeconds, 1, 600),
            PostMeetingHookMaxAttempts = Math.Clamp(settings.PostMeetingHookMaxAttempts, 1, 3),
            AutoExportMarkdownDirectory = settings.AutoExportMarkdownDirectory?.Trim() ?? "",
            AutoExportMarkdownContent = NormalizeAutoExportContent(settings.AutoExportMarkdownContent),
            ComputerUsePlannerProvider = NormalizeComputerUseProvider(settings.ComputerUsePlannerProvider),
            ComputerUsePlannerModel = settings.ComputerUsePlannerModel?.Trim() ?? "",
            ComputerUsePlannerTimeoutSeconds = Math.Clamp(settings.ComputerUsePlannerTimeoutSeconds, 5, 120),
            ComputerUsePerActionTimeoutSeconds = Math.Clamp(settings.ComputerUsePerActionTimeoutSeconds, 1, 30),
            ComputerUseMaximumActionCount = Math.Clamp(settings.ComputerUseMaximumActionCount, 1, 20),
            ComputerUseAllowedApplications = NormalizeDelimitedAllowlist(settings.ComputerUseAllowedApplications),
            ComputerUseAllowedBrowserDomains = NormalizeDelimitedAllowlist(settings.ComputerUseAllowedBrowserDomains),
            ComputerUseBrowserInterface = NormalizeComputerUseBrowserInterface(settings.ComputerUseBrowserInterface),
            ComputerUseBrowserEndpoint = NormalizeLoopbackEndpoint(settings.ComputerUseBrowserEndpoint),
            ResolvedOpenAIApiKey = "",
            ResolvedOpenRouterApiKey = "",
            ResolvedCustomLlmApiKey = "",
            ResolvedAnthropicApiKey = "",
            ResolvedGeminiApiKey = ""
        };
        _json.Save(_settingsPath, sanitized, saveMode);
        return sanitized;
    }

    public void SaveSecret(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _secretStore.Delete(key);
        }
        else
        {
            _secretStore.Write(key, value.Trim());
        }
    }

    public string ReadSecret(string key) => _secretStore.Read(key) ?? "";
    public bool IsSecretConfigured(string key) => _secretStore.IsConfigured(key);

    /// <summary>
    /// The authoritative post-deserialization normalization boundary. Every non-nullable
    /// <see cref="MuesliSettings"/> field is coerced here, so explicit JSON <c>null</c>, malformed
    /// values and null nested collections cannot reach product code. Covered by a reflection contract
    /// test that fails when a new non-nullable property is added without normalization.
    /// </summary>
    internal static MuesliSettings NormalizeAfterDeserialization(MuesliSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with
        {
            UserName = settings.UserName ?? "",
            OnboardingUseCase = OnboardingUseCases.Resolve(settings.OnboardingUseCase),
            Hotkey = DefaultIfBlank(settings.Hotkey, "F8").Trim(),
            PasteBehavior = DefaultIfBlank(settings.PasteBehavior, "active-app").Trim(),
            PasteShortcut = settings.PasteShortcut is "ctrl-shift-v" or "shift-insert" ? settings.PasteShortcut : "ctrl-v",
            MeetingRecordingHotkey = DefaultIfBlank(settings.MeetingRecordingHotkey, "Ctrl+Alt+R").Trim(),
            MeetingRecordingFormat = settings.MeetingRecordingFormat == "m4a" ? "m4a" : "wav",
            CotypistSuggestionLength = Muesli.Windows.Cotypist.CotypistOptions.Normalize(settings.CotypistSuggestionLength, ["word", "phrase", "sentence"], "sentence"),
            CotypistFrequency = Muesli.Windows.Cotypist.CotypistOptions.Normalize(settings.CotypistFrequency, ["fewer", "balanced", "more"], "balanced"),
            CotypistWordPause = Muesli.Windows.Cotypist.CotypistOptions.Normalize(settings.CotypistWordPause, ["fast", "normal", "relaxed"], "normal"),
            CotypistDisabledApps = (settings.CotypistDisabledApps ?? []).Where(app => !string.IsNullOrWhiteSpace(app)).Select(app => app.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            CotypistModel = Muesli.Windows.Cotypist.CotypistModels.Get(settings.CotypistModel).Id,
            QuillHotkey = DefaultIfBlank(settings.QuillHotkey, "F9").Trim(),
            QuillBackend = QuillBackends.Normalize(settings.QuillBackend),
            CleanupSource = MeetingSummaryService.IsHostedProvider(settings.CleanupSource ?? "") ? settings.CleanupSource! : "local",
            CustomCleanupPrompts = NormalizeCleanupPrompts(settings.CustomCleanupPrompts),
            ActiveCleanupPromptId = CleanupPrompts.Resolve(settings.ActiveCleanupPromptId, NormalizeCleanupPrompts(settings.CustomCleanupPrompts)).Id,
            DictationModelId = NormalizePersistedModelId(settings.DictationModelId),
            FinalMeetingModelId = NormalizePersistedModelId(settings.FinalMeetingModelId),
            LiveTranscriptOwnership = NormalizeOwnership(settings.LiveTranscriptOwnership),
            RecordingColorHex = NormalizeColorHex(settings.RecordingColorHex),
            IndicatorStyle = string.Equals(settings.IndicatorStyle?.Trim(), "minimal", StringComparison.OrdinalIgnoreCase) ? "minimal" : "classic",
            MeetingSummaryProvider = DefaultIfBlank(settings.MeetingSummaryProvider, "local").Trim(),
            MeetingSummaryTemplate = DefaultIfBlank(settings.MeetingSummaryTemplate, "standard").Trim(),
            MeetingSummaryPromptOverride = settings.MeetingSummaryPromptOverride ?? "",
            PostMeetingHookExecutablePath = settings.PostMeetingHookExecutablePath?.Trim() ?? "",
            PostMeetingHookTranscriptPolicy = NormalizeHookTranscriptPolicy(settings.PostMeetingHookTranscriptPolicy),
            PostMeetingHookTimeoutSeconds = Math.Clamp(settings.PostMeetingHookTimeoutSeconds, 1, 600),
            PostMeetingHookMaxAttempts = Math.Clamp(settings.PostMeetingHookMaxAttempts, 1, 3),
            AutoExportMarkdownDirectory = settings.AutoExportMarkdownDirectory?.Trim() ?? "",
            AutoExportMarkdownContent = NormalizeAutoExportContent(settings.AutoExportMarkdownContent),
            ComputerUsePlannerProvider = NormalizeComputerUseProvider(settings.ComputerUsePlannerProvider),
            ComputerUsePlannerModel = settings.ComputerUsePlannerModel?.Trim() ?? "",
            ComputerUseReasoningEffort = settings.ComputerUseReasoningEffort?.Trim().ToLowerInvariant() ?? "",
            ComputerUseTimeoutSeconds = Math.Clamp(settings.ComputerUseTimeoutSeconds, 1, 600),
            ComputerUseHotkey = DefaultIfBlank(settings.ComputerUseHotkey, ComputerUseConfiguration.DefaultHotkey).Trim(),
            ComputerUsePlannerTimeoutSeconds = Math.Clamp(settings.ComputerUsePlannerTimeoutSeconds, 5, 120),
            ComputerUsePerActionTimeoutSeconds = Math.Clamp(settings.ComputerUsePerActionTimeoutSeconds, 1, 30),
            ComputerUseMaximumActionCount = Math.Clamp(settings.ComputerUseMaximumActionCount, 1, 20),
            ComputerUseAllowedApplications = NormalizeDelimitedAllowlist(settings.ComputerUseAllowedApplications),
            ComputerUseAllowedBrowserDomains = NormalizeDelimitedAllowlist(settings.ComputerUseAllowedBrowserDomains),
            ComputerUseBrowserInterface = NormalizeComputerUseBrowserInterface(settings.ComputerUseBrowserInterface),
            ComputerUseBrowserEndpoint = NormalizeLoopbackEndpoint(settings.ComputerUseBrowserEndpoint),
            IndicatorAnchor = DefaultIfBlank(settings.IndicatorAnchor, "Middle Right").Trim(),
            DictionarySuggestions = NormalizeDictionarySuggestions(settings.DictionarySuggestions),
            DismissedDictionarySuggestionKeys = settings.DismissedDictionarySuggestionKeys?.Where(key => !string.IsNullOrWhiteSpace(key)).ToArray() ?? [],
            ModelLanguages = NormalizeModelLanguages(settings.ModelLanguages),
            BodhanOutputMode = BodhanModels.NormalizeOutputMode(settings.BodhanOutputMode),
            ExecutionProvider = NormalizeExecutionProvider(settings.ExecutionProvider),
            CleanupModelId = CleanupModelCatalog.Normalize(settings.CleanupModelId),
            OpenAIModel = DefaultIfBlank(settings.OpenAIModel, SummaryModelPreset.OpenAIModels[0].Id).Trim(),
            ChatGptModel = (settings.ChatGptModel ?? "").Trim(),
            ClaudeCodeModel = (settings.ClaudeCodeModel ?? "").Trim(),
            AnthropicModel = (settings.AnthropicModel ?? "").Trim(),
            DictationProvider = DictationProviders.Normalize(settings.DictationProvider),
            OpenAIDictationModel = (settings.OpenAIDictationModel ?? "").Trim(),
            OpenRouterDictationModel = (settings.OpenRouterDictationModel ?? "").Trim(),
            GeminiDictationModel = (settings.GeminiDictationModel ?? "").Trim(),
            DictationAudioThresholdMinutes = Math.Clamp(settings.DictationAudioThresholdMinutes, 1, 24 * 60),
            ClaudeCodeExecutablePath = (settings.ClaudeCodeExecutablePath ?? "").Trim(),
            ChatGptSummaryModel = settings.ChatGptSummaryModel?.Trim() ?? "",
            MeetingSummaryReasoningEffort = settings.MeetingSummaryReasoningEffort?.Trim().ToLowerInvariant() ?? "",
            MeetingSummaryMaxOutputTokens = MeetingSummaryOutputPolicy.NormalizedLimit(settings.MeetingSummaryMaxOutputTokens),
            DictationAppFormattingRules = DictationAppFormattingRule.Normalize(settings.DictationAppFormattingRules),
            DictationFormattingTemplates = DictationFormattingTemplate.Normalize(settings.DictationFormattingTemplates),
            OpenRouterModel = DefaultIfBlank(settings.OpenRouterModel, "stepfun/step-3.5-flash:free").Trim(),
            OllamaEndpoint = NormalizeOllamaEndpoint(settings.OllamaEndpoint),
            OllamaModel = DefaultIfBlank(settings.OllamaModel, "llama3.1:8b").Trim(),
            LmStudioEndpoint = NormalizeOllamaEndpoint(settings.LmStudioEndpoint, "http://localhost:1234"),
            LmStudioModel = settings.LmStudioModel?.Trim() ?? "",
            CustomLlmEndpoint = NormalizeAbsoluteHttpEndpoint(settings.CustomLlmEndpoint, "http://localhost:8080/v1/chat/completions"),
            CustomLlmModel = settings.CustomLlmModel?.Trim() ?? "",
            UpdateManifestUrl = NormalizeOptionalHttpUrl(settings.UpdateManifestUrl),
            UpdateSignatureUrl = NormalizeOptionalHttpUrl(settings.UpdateSignatureUrl),
            UpdatePublisherPublicKeySha256 = NormalizeOptionalSha256(settings.UpdatePublisherPublicKeySha256),
            Theme = DefaultIfBlank(settings.Theme, "dark").Trim(),
            SidebarOrder = settings.SidebarOrder ?? "",
            MeetingFolderOrder = settings.MeetingFolderOrder ?? [],
            SeenNewFeatures = settings.SeenNewFeatures ?? [],
            ResolvedOpenAIApiKey = settings.ResolvedOpenAIApiKey ?? "",
            ResolvedOpenRouterApiKey = settings.ResolvedOpenRouterApiKey ?? "",
            ResolvedCustomLlmApiKey = settings.ResolvedCustomLlmApiKey ?? "",
            ResolvedAnthropicApiKey = settings.ResolvedAnthropicApiKey ?? "",
            GeminiModel = (settings.GeminiModel ?? "").Trim(),
            ResolvedGeminiApiKey = settings.ResolvedGeminiApiKey ?? "",
        };
    }

    private static string DefaultIfBlank(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string NormalizeColorHex(string? value)
    {
        var candidate = (value ?? "").Trim().TrimStart('#');
        return candidate.Length == 6 && candidate.All(Uri.IsHexDigit) ? candidate.ToLowerInvariant() : "1e1e2e";
    }

    private static string NormalizeOllamaEndpoint(string? value, string fallback = "http://localhost:11434")
    {
        var candidate = (value ?? "").Trim();
        return Uri.TryCreate(candidate, UriKind.Absolute, out var endpoint) &&
               (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps)
            ? endpoint.GetLeftPart(UriPartial.Authority)
            : fallback;
    }

    private static string NormalizeAbsoluteHttpEndpoint(string? value, string fallback)
    {
        var candidate = (value ?? "").Trim();
        return Uri.TryCreate(candidate, UriKind.Absolute, out var endpoint) &&
               (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps)
            ? candidate
            : fallback;
    }

    /// <summary>An empty value disables the update check; a malformed URL does the same, fail-closed.</summary>
    private static string NormalizeOptionalHttpUrl(string? value)
    {
        var candidate = (value ?? "").Trim();
        if (candidate.Length == 0)
        {
            return "";
        }

        return Uri.TryCreate(candidate, UriKind.Absolute, out var endpoint) &&
               (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps)
            ? candidate
            : "";
    }

    private static string NormalizeOptionalSha256(string? value)
    {
        var candidate = (value ?? "").Trim().ToLowerInvariant();
        return candidate.Length == 64 && candidate.All(Uri.IsHexDigit) ? candidate : "";
    }

    private static IReadOnlyList<CleanupPromptPreset> NormalizeCleanupPrompts(IReadOnlyList<CleanupPromptPreset>? presets) =>
        (presets ?? []).Where(preset => preset is not null && !string.IsNullOrWhiteSpace(preset.Id) &&
            !string.IsNullOrWhiteSpace(preset.Name) && !string.IsNullOrWhiteSpace(preset.Prompt)).ToList();

    private static IReadOnlyList<DictionarySuggestion> NormalizeDictionarySuggestions(
        IReadOnlyList<DictionarySuggestion>? suggestions) =>
        suggestions is null
            ? []
            : suggestions
                .Where(item => item is not null)
                .Select(item => item with
                {
                    Observed = item.Observed ?? "",
                    Replacement = item.Replacement ?? "",
                    AppContext = item.AppContext ?? "",
                    OccurrenceCount = Math.Max(1, item.OccurrenceCount)
                })
                .Where(item => !string.IsNullOrWhiteSpace(item.Observed))
                .ToArray();

    /// <summary>
    /// Keeps only known model ids with a language the model actually supports, coercing invalid or
    /// obsolete choices to that model's default.
    /// </summary>
    private static IReadOnlyDictionary<string, string> NormalizeModelLanguages(
        IReadOnlyDictionary<string, string>? languages)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (languages is null)
        {
            return result;
        }

        foreach (var pair in languages)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) continue;
            if (!TranscriptionModelCatalog.TryGet(pair.Key, out var model)) continue;
            if (string.IsNullOrWhiteSpace(pair.Value)) continue;
            // MAC-24: an unsupported saved code is kept (a newer build or another model may support it); it is
            // never rewritten to auto-detect. Runtime resolution falls back to the model default.
            result[model.Id] = ModelLanguageSupport.IsSupported(model, pair.Value) ? ModelLanguageSupport.Normalize(model, pair.Value) : pair.Value.Trim();
        }

        return result;
    }

    private static string NormalizePersistedModelId(string? modelId) =>
        TranscriptionModelCatalog.TryGet(modelId, out var model)
            ? model.Id
            : TranscriptionModelCatalog.DefaultModelId;

    /// <summary>
    /// Coerces a persisted execution-provider string to a value the runtime understands. An
    /// obsolete or invalid value falls back to Automatic rather than selecting a different provider
    /// behind the user's back; <c>directml</c> is preserved so the UI can explain why it is not used.
    /// </summary>
    private static string NormalizeExecutionProvider(string? value) =>
        ExecutionProviderService.ToSettingValue(ExecutionProviderService.Parse(value));

    private static string? NormalizeStreamingModelId(string? modelId) =>
        StreamingModelCatalog.Get(modelId)?.Id;

    // As on macOS, what is transcribed during the meeting is the final transcript; there is no
    // "preview only" mode that transcribes the whole recording again after Stop. Older settings
    // files that say "preview-only" are read as unified.
    private static string NormalizeOwnership(string? value) => LiveTranscriptOwnershipDescriptor.UnifiedSettingValue;

    private static string NormalizeHookTranscriptPolicy(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "inline" => "inline",
        "auto-export-path" => "auto-export-path",
        _ => "metadata-only"
    };

    private static string NormalizeAutoExportContent(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "transcript" => "transcript",
        "full-meeting" => "full-meeting",
        _ => "notes"
    };

    private static string NormalizeComputerUseProvider(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "openai" => "openai",
        "chatgpt" => "chatgpt",
        _ => "none"
    };

    private static string NormalizeComputerUseBrowserInterface(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "loopback-devtools" => "loopback-devtools",
        _ => "none"
    };

    private static string NormalizeDelimitedAllowlist(string? value) => string.Join("; ",
        (value ?? "")
        .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(entry => entry.ToLowerInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase));

    private static string NormalizeLoopbackEndpoint(string? value)
    {
        var candidate = value?.Trim() ?? "";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttp ||
            !endpoint.IsLoopback)
        {
            return "http://127.0.0.1:9222";
        }
        return endpoint.GetLeftPart(UriPartial.Authority);
    }

    private static string? ResolveLegacyModelId(MuesliSettings settings)
    {
        foreach (var candidate in new[]
                 {
                     settings.LegacyTranscriptionModelIdForMigration,
                     settings.LegacyAsrEngineForMigration
                 })
        {
            if (TranscriptionModelCatalog.TryGet(candidate, out var model))
            {
                return model.Id;
            }
        }

        var profile = settings.LegacyDictationModelProfileForMigration ?? settings.LegacyModelProfileForMigration;
        return profile?.Trim().ToLowerInvariant() switch
        {
            "tiny" or "tiny.en" => "whisper-tiny-en",
            "small" or "small.en" => "whisper-small-en",
            "medium" or "medium.en" or "large-v3" => "whisper-medium-en",
            _ => settings.LegacyTranscriptionModelIdForMigration ?? settings.LegacyAsrEngineForMigration
        };
    }
}

public sealed record MuesliSettings
{
    public const int CurrentSchemaVersion = 11;
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string UserName { get; init; } = "";

    /// <summary>What setup was told muesli is for (macOS onboarding_use_case values).</summary>
    public string OnboardingUseCase { get; init; } = OnboardingUseCases.Everything;
    public string Hotkey { get; init; } = "F8";
    public string PasteBehavior { get; init; } = "active-app";
    public string DictationModelId { get; init; } = TranscriptionModelCatalog.DefaultModelId;

    /// <summary>
    /// Who transcribes dictation: <c>local</c> (the default), <c>openai</c> or <c>openrouter</c>. A hosted
    /// provider receives the recorded audio; <see cref="DictationModelId"/> stays selected as the
    /// fallback and for switching back.
    /// </summary>
    public string DictationProvider { get; init; } = DictationProviders.Local;

    /// <summary>OpenAI transcription model; blank means the default.</summary>
    public string OpenAIDictationModel { get; init; } = "";

    /// <summary>OpenRouter transcription model id (provider/model). There is no default.</summary>
    public string OpenRouterDictationModel { get; init; } = "";
    public string GeminiDictationModel { get; init; } = "";
    public bool RetainLongDictationAudio { get; init; }
    public int DictationAudioThresholdMinutes { get; init; } = 1;
    public string FinalMeetingModelId { get; init; } = TranscriptionModelCatalog.DefaultModelId;
    public string? LiveMeetingModelId { get; init; }
    public string LiveTranscriptOwnership { get; init; } = LiveTranscriptOwnershipDescriptor.UnifiedSettingValue;

    /// <summary>
    /// Requested execution provider: <c>auto</c>, <c>cpu</c>, <c>cuda</c>, or <c>directml</c>.
    /// Changing between the CPU and CUDA native runtimes needs a restart because the two builds
    /// cannot be swapped safely inside a loaded process.
    /// </summary>
    public string ExecutionProvider { get; init; } = "auto";

    /// <summary>Selected local cleanup model id, or empty when none is chosen.</summary>
    public string CleanupModelId { get; init; } = "";

    public bool ShowLiveWaveformOnHover { get; init; }
    [JsonPropertyName("TranscriptionModelId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? LegacyTranscriptionModelIdForMigration { get; init; }
    [JsonPropertyName("AsrEngine")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? LegacyAsrEngineForMigration { get; init; }
    [JsonPropertyName("ModelProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? LegacyModelProfileForMigration { get; init; }
    [JsonPropertyName("DictationModelProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? LegacyDictationModelProfileForMigration { get; init; }
    public bool OnboardingCompleted { get; init; }
    public int LastCompletedFeatureTourVersion { get; init; }
    /// <summary>macOS featureTour.lastLaunchedVersion: the app version that last ran.</summary>
    public string? FeatureTourLastLaunchedVersion { get; init; }
    /// <summary>macOS featureTour.lastPresentedVersion: the newest What's New tour already offered.</summary>
    public string? FeatureTourLastPresentedVersion { get; init; }
    public string SidebarOrder { get; init; } = "";
    public double SidebarWidth { get; init; } = Shell.SidebarPresentation.DefaultExpandedWidth;
    public IReadOnlyList<string> MeetingFolderOrder { get; init; } = [];
    public IReadOnlyList<string> SeenNewFeatures { get; init; } = [];
    /// <summary>macOS push_to_talk: off releases the dictation shortcut entirely.</summary>
    public bool PushToTalkEnabled { get; init; } = true;
    public bool EnableDoubleTapDictation { get; init; }
    /// <summary>
    /// macOS enable_buffered_live_dictation: hands-free local dictation types committed text into the
    /// focused field while you speak, then applies enabled cleanup when you stop. Off by default.
    /// </summary>
    public bool EnableBufferedLiveDictation { get; init; }
    /// <summary>macOS meeting_shortcut: off by default, so no key is taken until the user opts in.</summary>
    public bool MeetingRecordingShortcutEnabled { get; init; }
    public string MeetingRecordingHotkey { get; init; } = "Ctrl+Alt+R";
    /// <summary>macOS Quill: off by default.</summary>
    public bool QuillEnabled { get; init; }
    public string QuillHotkey { get; init; } = "F9";
    /// <summary>macOS quil_backend: "local" (the default, Qwen Basic on this PC) or "chatgpt" (the signed-in account).</summary>
    public string QuillBackend { get; init; } = QuillBackends.Local;
    public bool PauseMediaDuringDictation { get; init; }
    public bool MuteAudioDuringDictation { get; init; }
    /// <summary>Keys sent to paste dictated text: "ctrl-v", "ctrl-shift-v" or "shift-insert".</summary>
    public string PasteShortcut { get; init; } = "ctrl-v";
    public int HotkeyTriggerThresholdMs { get; init; } = HotkeyTriggerTiming.DefaultThresholdMilliseconds;
    public string RecordingColorHex { get; init; } = "1e1e2e";
    /// <summary>Idle indicator style: <c>classic</c> pill or macOS-style <c>minimal</c> grip.</summary>
    public string IndicatorStyle { get; init; } = "classic";
    public bool RemoveFillerWords { get; init; } = true;
    public bool EnableLocalCleanup { get; init; }
    /// <summary>
    /// macOS cleanup_source: "local" runs the downloaded cleanup model; a summary provider id
    /// ("chatgpt", "openai", ...) sends the dictation to that provider with its saved key and model.
    /// </summary>
    public string CleanupSource { get; init; } = "local";
    /// <summary>macOS app_context: send the focused app, nearby text and selection with hosted cleanup.</summary>
    public bool EnableAppContext { get; init; }
    /// <summary>macOS enable_dictation_ocr_context: add the target window's OCR text to app context.</summary>
    public bool EnableDictationOcrContext { get; init; }
    /// <summary>macOS enable_automatic_diagnostic_issue_prompts: offer an anonymized issue after a hard failure.</summary>
    public bool EnableAutomaticDiagnosticIssuePrompts { get; init; }
    /// <summary>macOS active_transcript_cleanup_prompt_id: the preset hosted cleanup sends.</summary>
    public string ActiveCleanupPromptId { get; init; } = CleanupPrompts.DefaultId;
    /// <summary>macOS custom_transcript_cleanup_prompts.</summary>
    public IReadOnlyList<CleanupPromptPreset> CustomCleanupPrompts { get; init; } = [];
    public bool StartAtLogin { get; init; }
    public bool AutoMeetingDetectionEnabled { get; init; } = true;
    public bool MeetingAutoStopEnabled { get; init; }
    public bool UseVocabularyInMeetings { get; init; } = true;
    public string MeetingSummaryProvider { get; init; } = "local";
    public string MeetingSummaryTemplate { get; init; } = "standard";
    public int MeetingSummaryRetryCount { get; init; } = MeetingSummaryRetryPolicy.DefaultRetryCount;
    /// <summary>macOS meeting_summary_max_output_tokens: null lets the provider decide (the default).</summary>
    public int? MeetingSummaryMaxOutputTokens { get; init; }
    /// <summary>macOS dictation_app_formatting_rules (MAC-15): output-only formatting per paste target app.</summary>
    public IReadOnlyList<DictationAppFormattingRule> DictationAppFormattingRules { get; init; } = [];
    public IReadOnlyList<DictationFormattingTemplate> DictationFormattingTemplates { get; init; } = [];
    public bool DictationFormattingSetupDismissed { get; init; }
    public string MeetingSummaryPromptOverride { get; init; } = "";
    public bool OpenDashboardOnLaunch { get; init; } = true;
    public bool SaveMeetingRecordings { get; init; } = true;
    /// <summary>macOS diarize_microphone_audio: opt-in split of the mic track into "Local speaker N".</summary>
    public bool DiarizeMicrophoneAudio { get; init; }
    // macOS cotypist_* settings (2f10b23d), with the same raw values. Used only when the Cotypist
    // helper is bundled (Muesli.Windows.Cotypist.CotypistAvailability).
    public string CotypistSuggestionLength { get; init; } = "sentence";
    public string CotypistFrequency { get; init; } = "balanced";
    public bool CotypistCompleteWords { get; init; } = true;
    public string CotypistWordPause { get; init; } = "normal";
    /// <summary>Process names of apps where Cotypist stays quiet.</summary>
    public IReadOnlyList<string> CotypistDisabledApps { get; init; } = [];
    public bool CotypistUseScreenContext { get; init; } = true;
    public string CotypistModel { get; init; } = "qwen3.5-0.8b-base";
    /// <summary>"wav" keeps lossless tracks; "m4a" compresses them once the transcript is final.</summary>
    public string MeetingRecordingFormat { get; init; } = "wav";
    public bool PostMeetingHookEnabled { get; init; }
    public string PostMeetingHookExecutablePath { get; init; } = "";
    public string PostMeetingHookTranscriptPolicy { get; init; } = "metadata-only";
    public int PostMeetingHookTimeoutSeconds { get; init; } = 30;
    public int PostMeetingHookMaxAttempts { get; init; } = 2;
    public bool AutoExportMarkdownEnabled { get; init; }
    public string AutoExportMarkdownDirectory { get; init; } = "";
    public string AutoExportMarkdownContent { get; init; } = "notes";

    /// <summary>
    /// Asks for an automatic PDF beside the Markdown copy. PDF still honors the EXP-01 QuestPDF
    /// release gate, so enabling this while the gate is closed fails closed and reports why.
    /// </summary>
    public bool AutoExportPdfEnabled { get; init; }
    public bool ComputerUseEnabled { get; init; }
    public string ComputerUsePlannerProvider { get; init; } = "none";
    public string ComputerUsePlannerModel { get; init; } = "";
    /// <summary>Planner thinking effort; empty or unsupported uses the model's default.</summary>
    public string ComputerUseReasoningEffort { get; init; } = "";
    /// <summary>Limits desktop observation and actions; planning and questions are excluded.</summary>
    public int ComputerUseTimeoutSeconds { get; init; } = 120;
    public string ComputerUseHotkey { get; init; } = ComputerUseConfiguration.DefaultHotkey;
    public int ComputerUsePlannerTimeoutSeconds { get; init; } = 30;
    public int ComputerUsePerActionTimeoutSeconds { get; init; } = 10;
    public int ComputerUseMaximumActionCount { get; init; } = 5;
    public string ComputerUseAllowedApplications { get; init; } = "";
    public string ComputerUseAllowedBrowserDomains { get; init; } = "";
    public bool ComputerUseIncludeWindowText { get; init; }
    public bool ComputerUseIncludeScreenshots { get; init; }
    public bool ComputerUseIncludeBrowserPageText { get; init; }
    public string ComputerUseBrowserInterface { get; init; } = "none";
    public string ComputerUseBrowserEndpoint { get; init; } = "http://127.0.0.1:9222";
    public bool ShowFloatingIndicator { get; init; } = true;
    public bool SoundEnabled { get; init; } = true;
    public string IndicatorAnchor { get; init; } = "Middle Right";
    public IReadOnlyList<DictionarySuggestion> DictionarySuggestions { get; init; } = [];
    /// <summary>
    /// macOS "Dictionary suggestions": after a paste, briefly read the focused field's text through
    /// UI Automation to notice corrections. Off by default, as on macOS.
    /// </summary>
    public bool EnableDictionaryCorrectionPrompts { get; init; }
    public IReadOnlyList<string> DismissedDictionarySuggestionKeys { get; init; } = [];

    /// <summary>Per-model language code selections, keyed by model id. Empty uses each model's default.</summary>
    public IReadOnlyDictionary<string, string> ModelLanguages { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>macOS bodhan_output_mode: native, mixed or romanized. Only Bodhan Flex honours it.</summary>
    public string BodhanOutputMode { get; init; } = "mixed";
    [JsonPropertyName("OpenAIApiKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? PlaintextOpenAIApiKeyForMigration { get; init; }
    [JsonIgnore]
    public string ResolvedOpenAIApiKey { get; init; } = "";
    public string OpenAIModel { get; init; } = SummaryModelPreset.OpenAIModels[0].Id;

    /// <summary>Model used with "Sign in with ChatGPT"; blank means the default preset.</summary>
    public string ChatGptModel { get; init; } = "";

    /// <summary>Claude Code model alias or id; blank follows Claude Code's own setting.</summary>
    public string ClaudeCodeModel { get; init; } = "";

    /// <summary>Optional path to the Claude Code CLI; blank lets Muesli find it.</summary>
    public string ClaudeCodeExecutablePath { get; init; } = "";

    /// <summary>Anthropic API model for meeting notes; blank means the default.</summary>
    public string AnthropicModel { get; init; } = "";
    [JsonIgnore]
    public string ResolvedAnthropicApiKey { get; init; } = "";
    public string GeminiModel { get; init; } = "";
    [JsonIgnore]
    public string ResolvedGeminiApiKey { get; init; } = "";
    /// <summary>macOS chatGPTModel: the ChatGPT-account summary and Ask Meetings model; empty means the first preset.</summary>
    public string ChatGptSummaryModel { get; init; } = "";
    /// <summary>macOS meetingSummaryReasoningEffort, shared by summaries and Ask Meetings; empty means the model default.</summary>
    public string MeetingSummaryReasoningEffort { get; init; } = "";
    [JsonPropertyName("OpenRouterApiKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string? PlaintextOpenRouterApiKeyForMigration { get; init; }
    [JsonIgnore]
    public string ResolvedOpenRouterApiKey { get; init; } = "";
    public string OpenRouterModel { get; init; } = "stepfun/step-3.5-flash:free";

    /// <summary>
    /// Ollama runs on the user's own machine, so it needs no credential and, on a loopback
    /// endpoint, no "transcript leaves this machine" disclosure. A non-loopback endpoint is a
    /// network destination and is disclosed as such — see <see cref="SummaryProviderDisclosure"/>.
    /// </summary>
    public string OllamaEndpoint { get; init; } = "http://localhost:11434";
    public string OllamaModel { get; init; } = "llama3.1:8b";

    /// <summary>
    /// LM Studio serves the OpenAI chat-completions contract on the user's own machine, so it needs
    /// no credential and, on a loopback endpoint, no off-machine disclosure.
    /// </summary>
    public string LmStudioEndpoint { get; init; } = "http://localhost:1234";
    public string LmStudioModel { get; init; } = "";

    /// <summary>
    /// User-supplied OpenAI-compatible chat-completions endpoint. The optional bearer token is kept
    /// in the credential store (<see cref="ResolvedCustomLlmApiKey"/>), never in this JSON.
    /// </summary>
    public string CustomLlmEndpoint { get; init; } = "http://localhost:8080/v1/chat/completions";
    public string CustomLlmModel { get; init; } = "";
    [JsonIgnore]
    public string ResolvedCustomLlmApiKey { get; init; } = "";
    public string Theme { get; init; } = "dark";
    public string? MicrophoneName { get; init; }
    public double? IndicatorLeft { get; init; }
    public double? IndicatorTop { get; init; }
    public bool CrashReportingEnabled { get; init; }
    public bool CrashReportingPromptShown { get; init; }

    /// <summary>
    /// App-side update channel (UPD-01). Empty manifest/signature URLs or an empty publisher pin
    /// disable the check entirely; a configured channel still fails closed unless the manifest
    /// verifies against this pinned RSA public-key SHA-256.
    /// </summary>
    public string UpdateManifestUrl { get; init; } = "";
    public string UpdateSignatureUrl { get; init; } = "";
    public string UpdatePublisherPublicKeySha256 { get; init; } = "";
}
