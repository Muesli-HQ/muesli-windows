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
        // Only a profile that never had a settings file is a new install. Anyone else keeps their
        // model, even when the file is from before a model was saved in it, or was damaged and set
        // aside by an earlier launch.
        var defaults = AtomicJsonFile.WasEverSaved(_settingsPath)
            ? new MuesliSettings()
            : new MuesliSettings
            {
                DictationModelId = TranscriptionModelCatalog.RecommendedModelId,
                FinalMeetingModelId = TranscriptionModelCatalog.RecommendedModelId
            };
        var result = _json.Load(_settingsPath, defaults);
        LastWarning = result.Warning;
        var settings = result.Value;
        if (settings.SchemaVersion > MuesliSettings.CurrentSchemaVersion)
        {
            _saveSuppressedToPreserveUnreadableOrFutureData = true;
            LastWarning =
                $"Your settings were saved by a newer version of muesli (settings schema {settings.SchemaVersion}). This version shows default settings and does not save changes. The file was left unchanged. Update muesli to use it again.";
            // The saved analytics choice cannot be read, so it must not default back to sharing.
            return new MuesliSettings { ShareUsageAnalytics = false };
        }
        if (result.HadCorruption)
        {
            // The file that held the current choice is unreadable. Defaults would turn analytics
            // back on, and so could the backup: it is the previous save, from before an opt-out.
            settings = settings with { ShareUsageAnalytics = false };
        }
        // Single normalization boundary: explicit JSON nulls, wrong-typed enum-like strings, invalid
        // colours/endpoints and null nested collections must never leak into the product object.
        settings = NormalizeAfterDeserialization(FoldBranchSettingNames(settings));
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
            MutedMeetingDetectionApps = settings.MutedMeetingDetectionApps ?? [],
            MeetingRecordingHotkey = MeetingRecordingShortcut.Normalize(settings.MeetingRecordingHotkey),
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
            else if (result.HadCorruption)
            {
                TrySaveRecovered(settings);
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

    private void TrySaveRecovered(MuesliSettings settings)
    {
        try { SaveSanitized(settings, AtomicJsonSaveMode.Recoverable); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static MuesliSettings FoldBranchSettingNames(MuesliSettings settings) => settings with
    {
        EnablePushToTalk = settings.BranchPushToTalkEnabledForMigration ?? settings.EnablePushToTalk,
        MuteSystemAudioDuringDictation = settings.BranchMuteAudioDuringDictationForMigration ?? settings.MuteSystemAudioDuringDictation,
        MeetingRecordingHotkeyEnabled = settings.BranchMeetingRecordingShortcutEnabledForMigration ?? settings.MeetingRecordingHotkeyEnabled,
        PasteShortcut = settings.PasteShortcut?.Replace('-', '_') ?? "",
        BranchPushToTalkEnabledForMigration = null,
        BranchMuteAudioDuringDictationForMigration = null,
        BranchMeetingRecordingShortcutEnabledForMigration = null
    };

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
            MutedMeetingDetectionApps = settings.MutedMeetingDetectionApps ?? [],
            MeetingRecordingHotkey = MeetingRecordingShortcut.Normalize(settings.MeetingRecordingHotkey),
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
            DictationRecordingMode = DictationRecordingModes.Normalize(settings.DictationRecordingMode),
            PasteShortcut = PasteShortcuts.Normalize(settings.PasteShortcut),
            DictationOutputMode = DictationOutputModes.Normalize(settings.DictationOutputMode),
            MicrophoneName = MicrophoneChoices.Normalize(settings.MicrophoneName),
            // Null only in a file from before the split: meetings keep the dictation microphone.
            MeetingMicrophoneName = MicrophoneChoices.Normalize(settings.MeetingMicrophoneName ?? settings.MicrophoneName) ?? "",
            MeetingSummaryProvider = DefaultIfBlank(settings.MeetingSummaryProvider, "local").Trim(),
            MeetingSummaryTemplate = DefaultIfBlank(settings.MeetingSummaryTemplate, "standard").Trim(),
            MeetingSummaryPromptOverride = settings.MeetingSummaryPromptOverride ?? "",
            PostMeetingHookExecutablePath = settings.PostMeetingHookExecutablePath?.Trim() ?? "",
            PostMeetingHookTranscriptPolicy = NormalizeHookTranscriptPolicy(settings.PostMeetingHookTranscriptPolicy),
            PostMeetingHookTimeoutSeconds = Math.Clamp(settings.PostMeetingHookTimeoutSeconds, 1, 600),
            PostMeetingHookMaxAttempts = Math.Clamp(settings.PostMeetingHookMaxAttempts, 1, 3),
            AutoExportMarkdownDirectory = settings.AutoExportMarkdownDirectory?.Trim() ?? "",
            AutoExportMarkdownContent = NormalizeAutoExportContent(settings.AutoExportMarkdownContent),
            MutedMeetingDetectionApps = settings.MutedMeetingDetectionApps ?? [],
            MeetingRecordingHotkey = MeetingRecordingShortcut.Normalize(settings.MeetingRecordingHotkey),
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
            DismissedDictionarySuggestionKeys = (settings.DismissedDictionarySuggestionKeys ?? [])
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Distinct(StringComparer.Ordinal)
                .TakeLast(DictionarySuggestionLedger.MaxDismissedKeys)
                .ToArray(),
            ModelLanguages = NormalizeModelLanguages(settings.ModelLanguages),
            BodhanOutputMode = BodhanModels.NormalizeOutputMode(settings.BodhanOutputMode),
            ExecutionProvider = NormalizeExecutionProvider(settings.ExecutionProvider),
            CleanupModelId = CleanupModelCatalog.Normalize(settings.CleanupModelId),
            OpenAIModel = DefaultIfBlank(settings.OpenAIModel, SummaryModelPreset.OpenAIModels[0].Id).Trim(),
            ChatGptModel = (settings.ChatGptModel ?? "").Trim(),
            MeetingSummaryReasoningEffort = (settings.MeetingSummaryReasoningEffort ?? "").Trim().ToLowerInvariant(),
            ClaudeCodeModel = (settings.ClaudeCodeModel ?? "").Trim(),
            AnthropicModel = (settings.AnthropicModel ?? "").Trim(),
            DictationProvider = DictationProviders.Normalize(settings.DictationProvider),
            OpenAIDictationModel = (settings.OpenAIDictationModel ?? "").Trim(),
            OpenRouterDictationModel = (settings.OpenRouterDictationModel ?? "").Trim(),
            GeminiDictationModel = (settings.GeminiDictationModel ?? "").Trim(),
            DictationAudioThresholdMinutes = Math.Clamp(settings.DictationAudioThresholdMinutes, 1, 24 * 60),
            ClaudeCodeExecutablePath = (settings.ClaudeCodeExecutablePath ?? "").Trim(),
            ChatGptSummaryModel = settings.ChatGptSummaryModel?.Trim() ?? "",
            MeetingSummaryMaxOutputTokens = MeetingSummaryOutputPolicy.NormalizedLimit(settings.MeetingSummaryMaxOutputTokens),
            DictationAppFormattingRules = DictationAppFormattingRule.Normalize(settings.DictationAppFormattingRules),
            DictationFormattingTemplates = DictationFormattingTemplate.Normalize(settings.DictationFormattingTemplates),
            DismissedFormattingSuggestions = DictationFormattingDismissals.Normalize(settings.DismissedFormattingSuggestions),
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
            Theme = Appearance.AppThemes.Normalize(settings.Theme),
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
                .Select(item => new DictionarySuggestion(
                    item.Observed ?? "",
                    item.Replacement ?? "",
                    string.IsNullOrWhiteSpace(item.ProducingRuleId) ? null : item.ProducingRuleId)
                {
                    AppName = item.AppName ?? "",
                    OccurrenceCount = Math.Max(1, item.OccurrenceCount)
                })
                // Both sides: a blank replacement would offer a rule that deletes the word.
                .Where(item => !string.IsNullOrWhiteSpace(item.Observed) && !string.IsNullOrWhiteSpace(item.Replacement))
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
    /// <summary>
    /// 12 added the dictation parity fields (correction suggestions, recording mode, paste shortcut,
    /// privacy mode). Older builds see a newer schema and leave the file unchanged instead of
    /// rewriting it without those fields.
    /// 13 added the meeting choices (recording save policy, auto-export file format, apps muted for
    /// meeting detection). An older build would drop them and rebuild different choices from the
    /// legacy fields: "Ask every time" would come back as "Always".
    /// 14 added the meeting recording shortcut; an older build would silently turn it off.
    /// 15 added the dictation settings round two (separate meeting microphone, the push-to-talk
    /// switch, the hover hint switch, pausing media and muting system audio while dictating, and
    /// voice notes). An older build would drop them: a turned-off shortcut would come back on.
    /// </summary>
    public const int CurrentSchemaVersion = 17;
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string UserName { get; init; } = "";

    /// <summary>What setup was told muesli is for (macOS onboarding_use_case values).</summary>
    public string OnboardingUseCase { get; init; } = OnboardingUseCases.Default;
    public string Hotkey { get; init; } = "F8";
    /// <summary>
    /// Read by nothing: insertion always pastes into the window focused when dictation started.
    /// Kept only so existing settings files keep round-tripping; do not give it meaning.
    /// </summary>
    public string PasteBehavior { get; init; } = "active-app";

    /// <summary>
    /// macOS <c>paste_shortcut</c>: how dictated text is inserted. <c>ctrl_v</c> (Automatic, the
    /// default), <c>ctrl_shift_v</c>, <c>shift_insert</c>, or <c>type</c> to type it out.
    /// See <see cref="PasteShortcuts"/>.
    /// </summary>
    public string PasteShortcut { get; init; } = PasteShortcuts.Automatic;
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

    /// <summary>
    /// "Show transcript on hover": hovering the meeting pill opens the live transcript, whose header
    /// holds Pause/Resume, as on macOS (<c>showMeetingTranscriptOnIndicatorHover</c>, default on).
    /// Saved files always carry this key, so the default only reaches new installs.
    /// </summary>
    public bool ShowLiveWaveformOnHover { get; init; } = true;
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
    [JsonPropertyName("PushToTalkEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? BranchPushToTalkEnabledForMigration { get; init; }
    [JsonPropertyName("MuteAudioDuringDictation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? BranchMuteAudioDuringDictationForMigration { get; init; }
    [JsonPropertyName("MeetingRecordingShortcutEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? BranchMeetingRecordingShortcutEnabledForMigration { get; init; }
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
    public bool EnableDoubleTapDictation { get; init; }
    /// <summary>
    /// macOS enable_buffered_live_dictation: hands-free local dictation types committed text into the
    /// focused field while you speak, then applies enabled cleanup when you stop. Off by default.
    /// </summary>
    public bool EnableBufferedLiveDictation { get; init; }
    /// <summary>macOS Quill: off by default.</summary>
    public bool QuillEnabled { get; init; }
    public string QuillHotkey { get; init; } = "F9";
    /// <summary>macOS quil_backend: "local" (the default, Qwen Basic on this PC) or "chatgpt" (the signed-in account).</summary>
    public string QuillBackend { get; init; } = QuillBackends.Local;

    /// <summary>
    /// macOS <c>dictation_combination_activation</c>: <c>push_to_talk</c> (hold to talk, the default)
    /// or <c>toggle</c> (press to start, press again to stop). Toggle needs a modifier + key
    /// shortcut; with any other shortcut dictation stays hold to talk.
    /// </summary>
    public string DictationRecordingMode { get; init; } = DictationRecordingModes.HoldToTalk;

    /// <summary>
    /// macOS "Privacy mode" (<c>private_mode</c>): new dictations are still pasted but are not saved
    /// to history, no audio is kept and no dictionary suggestions are made from them. A dictation is
    /// private if the mode was on when it started or is on when it finishes. Off by default.
    /// </summary>
    public bool PrivateMode { get; init; }

    /// <summary>
    /// macOS <c>enable_push_to_talk</c>: the dictation shortcut is listened for. Off lets the key
    /// reach other apps; dictation still starts from the dashboard and the tray. On by default.
    /// </summary>
    public bool EnablePushToTalk { get; init; } = true;

    /// <summary>
    /// macOS <c>show_hotkey_on_floating_indicator</c> ("Show keyboard shortcut on hover"). macOS
    /// defaults it off; Windows has always shown the hint, so it stays on here.
    /// </summary>
    public bool ShowHotkeyOnFloatingIndicator { get; init; } = true;

    /// <summary>
    /// macOS <c>pause_media_during_dictation</c>: media that is playing through speakers is paused
    /// while dictating and resumed afterwards. Not while a meeting records. Off by default.
    /// </summary>
    public bool PauseMediaDuringDictation { get; init; }

    /// <summary>
    /// macOS <c>mute_system_audio_during_dictation</c>: speakers are muted while dictating and
    /// restored afterwards. Not on headphones, and not while a meeting records. Off by default.
    /// </summary>
    public bool MuteSystemAudioDuringDictation { get; init; }

    /// <summary>
    /// What the dictation shortcut produces: <c>paste</c> (into the app in front, the default) or
    /// <c>voice_note</c> (saved to Dictations without pasting, macOS voice notes).
    /// See <see cref="DictationOutputModes"/>.
    /// </summary>
    public string DictationOutputMode { get; init; } = DictationOutputModes.Paste;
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
    public IReadOnlyList<string> DismissedFormattingSuggestions { get; init; } = [];
    public string MeetingSummaryPromptOverride { get; init; } = "";
    public bool OpenDashboardOnLaunch { get; init; } = true;
    /// <summary>macOS diarize_microphone_audio: opt-in split of the mic track into "Local speaker N".</summary>
    public bool DiarizeMicrophoneAudio { get; init; }
    public bool MeetingAutoStopEnabled { get; init; }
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

    /// <summary>
    /// Legacy keep/delete switch. Every saved settings file carries it, so its default only reaches
    /// new installs: false, which makes their recording policy macOS's default, Never. Still written
    /// beside <see cref="MeetingRecordingSavePolicy"/> for older builds.
    /// </summary>
    public bool SaveMeetingRecordings { get; init; }

    /// <summary>
    /// macOS "Save meeting recordings": "never", "prompt" (Ask every time) or "always". Null in files
    /// written before the choice; <see cref="MeetingRecordingSavePolicies.Resolve"/> then derives it
    /// from <see cref="SaveMeetingRecordings"/>.
    /// </summary>
    public string? MeetingRecordingSavePolicy { get; init; }

    /// <summary>
    /// Ids from <see cref="MeetingDetectionApps"/> whose detected calls never raise the
    /// "Meeting detected" prompt (macOS <c>mutedMeetingDetectionAppBundleIDs</c>). Empty by default.
    /// </summary>
    public IReadOnlyList<string> MutedMeetingDetectionApps { get; init; } = [];

    /// <summary>
    /// macOS <c>enableMeetingRecordingHotkey</c>: a global shortcut that starts a meeting, or stops
    /// the one recording. Off by default, as on macOS.
    /// </summary>
    public bool MeetingRecordingHotkeyEnabled { get; init; }

    /// <summary>macOS <c>meetingRecordingHotkey</c> (⌘⇧R there, Ctrl+Shift+R here).</summary>
    public string MeetingRecordingHotkey { get; init; } = MeetingRecordingShortcut.DefaultGesture;
    public bool PostMeetingHookEnabled { get; init; }
    public string PostMeetingHookExecutablePath { get; init; } = "";
    public string PostMeetingHookTranscriptPolicy { get; init; } = "metadata-only";
    public int PostMeetingHookTimeoutSeconds { get; init; } = 30;
    public int PostMeetingHookMaxAttempts { get; init; } = 2;
    public bool AutoExportMarkdownEnabled { get; init; }
    public string AutoExportMarkdownDirectory { get; init; } = "";
    public string AutoExportMarkdownContent { get; init; } = "notes";

    /// <summary>
    /// Legacy "Also export PDF" switch. Still written alongside <see cref="AutoExportFileFormat"/>
    /// so an older build reading this file keeps exporting PDFs, and read only when that field is
    /// absent.
    /// </summary>
    public bool AutoExportPdfEnabled { get; init; }

    /// <summary>
    /// The macOS auto-export file format: "markdown", "pdf" or "markdown_and_pdf". Null in files
    /// written before the format picker; <see cref="AutoExportFileFormats.Resolve"/> then derives
    /// it from <see cref="AutoExportPdfEnabled"/>.
    /// </summary>
    public string? AutoExportFileFormat { get; init; }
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
    public bool ShareUsageAnalytics { get; init; } = true;
    public bool ShowFloatingIndicator { get; init; } = true;
    public bool SoundEnabled { get; init; } = true;
    public string IndicatorAnchor { get; init; } = "Middle Right";
    public IReadOnlyList<DictionarySuggestion> DictionarySuggestions { get; init; } = [];
    /// <summary>
    /// macOS <c>enable_dictionary_correction_prompts</c>: after a dictation is pasted, briefly read the
    /// focused text box to notice corrections and offer them as dictionary entries. Off by default.
    /// </summary>
    public bool EnableDictionaryCorrectionPrompts { get; init; }

    /// <summary>Corrections the user answered "Ignore" to; never offered again (macOS keeps 200).</summary>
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

    /// <summary>
    /// macOS <c>meetingSummaryReasoningEffort</c>: the thinking level for ChatGPT and OpenAI models, shared
    /// by meeting summaries and chat. Blank keeps each model's default.
    /// </summary>
    public string MeetingSummaryReasoningEffort { get; init; } = "";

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
    /// <summary>The dictation microphone; null is Automatic (the Windows default input).</summary>
    public string? MicrophoneName { get; init; }

    /// <summary>
    /// The meeting microphone (macOS <c>meeting_input_device_uid</c>); empty is Automatic. Absent
    /// from files written before the split, which load it as the dictation microphone so meetings
    /// keep recording from the same device.
    /// </summary>
    public string? MeetingMicrophoneName { get; init; }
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
