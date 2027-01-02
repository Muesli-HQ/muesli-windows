using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>What the Models status bar is reporting, independent of any UI type.</summary>
public enum ModelStatusTone
{
    Informational,
    Success,
    Error
}

/// <summary>
/// P6-01. The page used to emit one card per catalog entry, so the six Whisper entries produced
/// six sibling cards all titled "Whisper" and the three Parakeet entries three titled
/// "Parakeet Family". macOS
/// (<c>ModelsView.swift:143-161, 654-742</c>) renders one card per family with a variant
/// popup. Families here are derived from the real catalog's
/// <see cref="NativeAsrModelKind"/> — no family, provider, or variant is invented.
/// </summary>
public partial class ModelsPageViewModel : ObservableObject, IDisposable
{
    private bool _disposed;
    private int _reloadQueued;
    private int _lingerReloadScheduled;
    private readonly WinUiModelsContext _models;
    private readonly WinUiSettingsContext _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppDialogService _dialogs;
    private readonly Dictionary<string, ModelFamilyCardItem> _families = new(StringComparer.Ordinal);
    /// <summary>Every card of the current tab. <see cref="Items"/> is what the search leaves of them.</summary>
    private IReadOnlyList<ModelFamilyCardItem> _cards = [];
    private bool _resetVariantSelection = true;

    public ModelsPageViewModel(
        WinUiModelsContext models,
        WinUiSettingsContext settings,
        IUiDispatcher dispatcher,
        IAppDialogService dialogs)
    {
        _models = models;
        _settings = settings;
        _dispatcher = dispatcher;
        _dialogs = dialogs;
        _models.ModelChanged += OnModelChanged;
        _settings.Changed += OnSettingsChanged;
        Reload();
    }

    /// <summary>
    /// Persists a per-model language choice and updates the live selection. Pooled native clients
    /// observe the change and rebuild their recognizer before the next transcription.
    /// </summary>
    public void SetLanguage(ModelVariantItem? item, string? code)
    {
        if (item is null || !TranscriptionModelCatalog.TryGet(item.Id, out var model)) return;
        var normalized = ModelLanguageSupport.Normalize(model, code);
        _settings.Update(settings => settings with
        {
            ModelLanguages = new Dictionary<string, string>(settings.ModelLanguages, StringComparer.OrdinalIgnoreCase)
            {
                [model.Id] = normalized
            }
        });
        item.ApplyLanguage(normalized);
        CloseStatus();
    }

    /// <summary>
    /// The TinyASR card chooses a language and the model follows from it. The choice is saved. Where TinyASR
    /// is already in use and the language is downloaded, it takes effect at once; otherwise the card offers
    /// the download or Set Active, and what is in use stays in use.
    /// </summary>
    private void ChooseTinyAsrLanguage(ModelFamilyCardItem card, TinyAsrLanguage language)
    {
        var settings = _settings.Update(settings => settings with
        {
            TinyAsrModelId = language.ModelId,
            ModelLanguages = new Dictionary<string, string>(settings.ModelLanguages, StringComparer.OrdinalIgnoreCase)
            {
                [language.ModelId] = language.Code
            }
        });
        var forMeetings = RoleIndex == 1;
        var active = TranscriptionModelCatalog.Get(forMeetings ? settings.FinalMeetingModelId : settings.DictationModelId);
        if (active.Kind == NativeAsrModelKind.TinyAsr && active.Id != language.ModelId && card.SelectedVariant is { IsReady: true })
        {
            _models.SetActive(language.ModelId, forMeetings);
        }

        Reload();
        CloseStatus();
    }

    [ObservableProperty] public partial IReadOnlyList<ModelFamilyCardItem> Items { get; private set; } = [];
    [ObservableProperty] public partial int RoleIndex { get; set; }
    [ObservableProperty] public partial int CategoryIndex { get; set; }
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    /// <summary>
    /// What the status bar is actually reporting. A running operation and a cancellation used to
    /// render with the Success severity's green tick, which claims an outcome that has not
    /// happened; the page maps this to the InfoBar severity instead.
    /// </summary>
    [ObservableProperty] public partial ModelStatusTone StatusTone { get; private set; } = ModelStatusTone.Informational;

    public bool IsCleanupCategory => CategoryIndex == 2;
    public bool HasItems => Items.Count > 0;

    /// <summary>
    /// The Dictation tab's local search. The other tabs show everything, and the text is still there on return.
    /// It only decides which cards are shown.
    /// </summary>
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    public bool CanSearch => CategoryIndex == 0;
    public bool HasSearchText => SearchText.Length > 0;
    /// <summary>The search hides every card. An empty catalog is a different state.</summary>
    public bool HasNoSearchResults => !IsCleanupCategory && Items.Count == 0 && _cards.Count > 0;
    public bool HasNoModels => !IsCleanupCategory && _cards.Count == 0;
    public string NoSearchResultsTitle => $"No models match “{SearchText.Trim()}”";

    public string RoleDescription => RoleIndex == 0
        ? "Choose the model used for push-to-talk dictation."
        : "Choose the final model used for recordings and imported meetings.";

    partial void OnRoleIndexChanged(int value)
    {
        if (value is 0 or 1 && CategoryIndex != value)
        {
            CategoryIndex = value;
        }
        OnPropertyChanged(nameof(RoleDescription));
        _resetVariantSelection = true;
        Reload();
    }

    partial void OnCategoryIndexChanged(int value)
    {
        if (value is 0 or 1 && RoleIndex != value)
        {
            RoleIndex = value;
        }
        OnPropertyChanged(nameof(IsCleanupCategory));
        OnPropertyChanged(nameof(RoleDescription));
        _resetVariantSelection = true;
        Reload();
    }

    partial void OnItemsChanged(IReadOnlyList<ModelFamilyCardItem> value) =>
        OnPropertyChanged(nameof(HasItems));

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        ApplySearch();
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    /// <summary>Filters the loaded cards. Nothing is read from disk or saved, so it is safe on every key press.</summary>
    private void ApplySearch()
    {
        var search = new ModelSearch(CanSearch ? SearchText : "");
        var shown = _cards.Where(card => card.ApplySearch(search)).ToList();
        foreach (var card in shown) card.RestoreSelection();
        if (!Items.SequenceEqual(shown)) Items = shown;
        OnPropertyChanged(nameof(CanSearch));
        OnPropertyChanged(nameof(HasNoSearchResults));
        OnPropertyChanged(nameof(HasNoModels));
        OnPropertyChanged(nameof(NoSearchResultsTitle));
    }

    [RelayCommand]
    private void Refresh() => Reload();

    [RelayCommand]
    private void SetActive(ModelVariantItem? item)
    {
        if (item is null || !item.IsReady) return;
        _models.SetActive(item.Id, forMeetings: RoleIndex == 1);
        Reload();
        CloseStatus();
    }

    /// <summary>
    /// Download, and resume after a pause or failure: the engine keeps verified files and partial
    /// bytes, so there is no separate Retry. Progress is not read from this call; the app-scoped
    /// lifecycle raises ModelChanged and the card reads the latest snapshot. Several cards may
    /// download at once, so the command allows concurrent executions.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PrepareAsync(ModelVariantItem? item, CancellationToken cancellationToken)
    {
        if (item is null) return;
        try
        {
            await _models.PrepareAsync(item.Id, null, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Paused: the card shows the paused state and its saved progress.
        }
        catch (Exception)
        {
            // The card shows the failure inline, from the lifecycle snapshot.
        }
        Reload();
    }

    /// <summary>Stops the transfer and keeps its bytes; Download resumes it.</summary>
    [RelayCommand]
    private void Pause(ModelVariantItem? item)
    {
        if (item is null || !item.CanPause) return;
        item.MarkPausing();
        _models.Cancel(item.Id);
    }

    [RelayCommand]
    private async Task DeleteAsync(ModelVariantItem? item, CancellationToken cancellationToken)
    {
        if (item is null || item.IsSelectedForAnyRole) return;
        // macOS ModelsView wording, except for the model that is stored in two formats.
        var choice = await _dialogs.ConfirmAsync(
            item.Model.HasTwoFormats
                ? "The downloaded ONNX and GGUF files and any unfinished downloads will be removed. Other Muesli installs using this account may share them. You can download the model again later."
                : "The downloaded model files will be removed from this PC. You can download the model again later.",
            $"Delete \"{item.DisplayName}\"?",
            cancellationToken);
        if (choice != AppDialogChoice.Primary) return;
        try
        {
            await _models.DeleteAsync(item.Id, cancellationToken);
            ShowStatus($"{item.DisplayName} was deleted.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not delete {item.DisplayName}: {exception.Message}", ModelStatusTone.Error);
        }
        Reload();
    }

    /// <summary>
    /// Rebuilds card state in place. The <see cref="ModelFamilyCardItem"/> and
    /// <see cref="ModelVariantItem"/> instances are reused across reloads so the variant popup
    /// keeps its selection while a download reports progress (progress calls this on every tick).
    /// </summary>
    private void Reload()
    {
        if (_disposed) return;
        RefreshAcceleration();
        if (CategoryIndex == 2)
        {
            ReloadCleanup();
            _cards = [];
            ApplySearch();
            return;
        }

        var settings = _models.Settings;
        var activeId = RoleIndex == 1 ? settings.FinalMeetingModelId : settings.DictationModelId;
        var reset = _resetVariantSelection;
        _resetVariantSelection = false;

        var ordered = new List<ModelFamilyCardItem>();
        var linger = TimeSpan.Zero;
        // The recommended model's family comes first; the rest keep the catalog's order.
        var groups = _models.Snapshots()
            .GroupBy(snapshot => ModelFamilyCatalog.KeyFor(snapshot.Model))
            .OrderBy(group => group.Any(snapshot => snapshot.Model.Id == TranscriptionModelCatalog.RecommendedModelId) ? 0 : 1);
        foreach (var group in groups)
        {
            if (!_families.TryGetValue(group.Key, out var family))
            {
                family = new ModelFamilyCardItem(ModelFamilyCatalog.Describe(group.Key, group.First().Model), ChooseTinyAsrLanguage);
                _families[group.Key] = family;
            }

            var familyLinger = family.Update(
                group.ToList(),
                activeId,
                settings,
                // Meetings load their model when a recording starts.
                RoleIndex == 0 ? _models.Preparation : null,
                reset);
            if (familyLinger > linger) linger = familyLinger;
            ordered.Add(family);
        }

        _cards = ordered;
        ApplySearch();
        if (linger > TimeSpan.Zero) ScheduleReload(linger);
    }

    // A finished download keeps its full bar on screen briefly (macOS keeps it for 1.5 s); one
    // reload after that hides it. Nothing else changes in between, so no event would trigger it.
    private void ScheduleReload(TimeSpan delay)
    {
        if (Interlocked.Exchange(ref _lingerReloadScheduled, 1) != 0) return;
        _ = Task.Delay(delay + TimeSpan.FromMilliseconds(50)).ContinueWith(
            _ =>
            {
                Interlocked.Exchange(ref _lingerReloadScheduled, 0);
                QueueReload();
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// A choice that worked shows on its own card, so it only closes an earlier outcome. Progress of
    /// a running operation stays.
    /// </summary>
    private void CloseStatus()
    {
        if (!IsProviderBusy && !CleanupItems.Any(item => item.IsBusy)) IsStatusOpen = false;
    }

    private void ShowStatus(string message, ModelStatusTone tone = ModelStatusTone.Success)
    {
        if (_disposed) return;
        StatusMessage = message;
        StatusTone = tone;
        IsStatusOpen = true;
    }

    // Lifecycle events arrive once per download/verification progress tick. Keep at most one
    // reload queued; it reads the latest state when it runs, so coalescing loses no update.
    private void OnModelChanged(object? sender, string modelId) => QueueReload();

    // The active model or a language can also change in Settings or Chat while this page is open.
    private void OnSettingsChanged(object? sender, MuesliSettings settings) => QueueReload();

    private void QueueReload()
    {
        if (Interlocked.Exchange(ref _reloadQueued, 1) != 0) return;
        if (!_dispatcher.TryEnqueue(RunQueuedReload))
        {
            Interlocked.Exchange(ref _reloadQueued, 0);
        }
    }

    private void RunQueuedReload()
    {
        Interlocked.Exchange(ref _reloadQueued, 0);
        if (_disposed) return;
        Reload();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _models.ModelChanged -= OnModelChanged;
        _settings.Changed -= OnSettingsChanged;
    }
}

/// <summary>
/// Family identity for the cards. Derived from the shipping catalog's
/// <see cref="NativeAsrModelKind"/>, so a catalog edit cannot leave the page showing a family
/// that no longer exists. The Parakeet and Whisper summaries are the macOS product's own copy for
/// those two cards (<c>04-models.png</c>); single-variant families use the model's own summary
/// exactly as the previous per-model cards did.
/// </summary>
internal static class ModelFamilyCatalog
{
    public const string TinyAsr = "tinyasr";

    public static string KeyFor(TranscriptionModelDefinition model) => model.Kind switch
    {
        NativeAsrModelKind.Parakeet or NativeAsrModelKind.ParakeetTransducer => "parakeet",
        NativeAsrModelKind.TinyAsr => TinyAsr,
        NativeAsrModelKind.Whisper => "whisper",
        NativeAsrModelKind.SenseVoice => "sensevoice",
        NativeAsrModelKind.Qwen3Asr => "qwen3-asr",
        NativeAsrModelKind.CohereTranscribe or NativeAsrModelKind.CohereTranscribe2 => "cohere-transcribe",
        _ => model.Id.ToLowerInvariant()
    };

    public static ModelFamilyDescriptor Describe(string key, TranscriptionModelDefinition first) => key switch
    {
        "parakeet" => new ModelFamilyDescriptor(
            key,
            "Parakeet Family",
            "NVIDIA",
            "",
            "The most responsive choices for everyday dictation, with multilingual and English-only options.",
            "Default: Unified",
            "parakeet-unified-en-int8",
            "nvidia-logo"),
        TinyAsr => new ModelFamilyDescriptor(
            key,
            "TinyASR",
            "Telegram",
            "",
            "Compact transcription for one language at a time. Choose the language you speak, then download it. Russian and Ukrainian share a download.",
            "",
            TranscriptionModelCatalog.TinyAsrDefaultModelId,
            "telegram-logo"),
        "whisper" => new ModelFamilyDescriptor(
            key,
            "Whisper",
            "OpenAI",
            "",
            "Dependable alternatives when you prefer Whisper's transcription style or need broader multilingual coverage.",
            "Default: Small",
            "whisper-small-en",
            "openai-logo"),
        "sensevoice" => new ModelFamilyDescriptor(key, "SenseVoice", "Alibaba", "", "", "", first.Id, "qwen-logo"),
        "qwen3-asr" => new ModelFamilyDescriptor(key, "Qwen3-ASR", "Alibaba", "", "", "", first.Id, "qwen-logo"),
        "cohere-transcribe" => new ModelFamilyDescriptor(
            key,
            "Cohere Transcribe",
            "Cohere",
            "",
            "Punctuated multilingual transcription. Nano is smaller, uses less memory and can detect the language.",
            "Recommended: Nano",
            TranscriptionModelCatalog.RecommendedModelId,
            "cohere-logo"),
        _ => new ModelFamilyDescriptor(key, first.DisplayName, "Local model", "", "", "", first.Id, "")
    };
}

internal sealed record ModelFamilyDescriptor(
    string Key,
    string Label,
    string Vendor,
    string Glyph,
    string Summary,
    string BadgeLabel,
    string DefaultModelId,
    // Repository-owned vendor mark filename (without extension), or "" for a neutral fallback.
    string LogoFile);

/// <summary>
/// One card. Owns the family's variants and the variant the card is currently showing.
/// </summary>
public sealed partial class ModelFamilyCardItem : ObservableObject
{
    private readonly ModelFamilyDescriptor _descriptor;
    private readonly Dictionary<string, ModelVariantItem> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<ModelFamilyCardItem, TinyAsrLanguage> _languageChosen;
    private List<ModelVariantItem> _variants = [];
    private TinyAsrLanguage? _selectedLanguage;
    private ModelVariantItem? _lastVariant;

    internal ModelFamilyCardItem(ModelFamilyDescriptor descriptor, Action<ModelFamilyCardItem, TinyAsrLanguage> languageChosen)
    {
        _descriptor = descriptor;
        _languageChosen = languageChosen;
    }

    public string Key => _descriptor.Key;
    public string FamilyLabel => _descriptor.Label;
    public string VendorLabel => _descriptor.Vendor;
    public string VendorGlyph => _descriptor.Glyph;

    /// <summary>Repository-owned vendor mark filename (no extension), or "" for a neutral glyph.</summary>
    public string LogoFile => _descriptor.LogoFile;
    public bool HasLogo => !string.IsNullOrWhiteSpace(LogoFile);
    /// <summary>macOS draws the OpenAI mark as a glyph in the text colour; other marks sit on a white tile.</summary>
    public bool UsesOpenAiGlyph => LogoFile == "openai-logo";
    public bool HasTileLogo => HasLogo && !UsesOpenAiGlyph;
    public string BadgeLabel => _descriptor.BadgeLabel;
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeLabel);

    public IReadOnlyList<ModelVariantItem> Variants => _variants;
    public bool HasVariantPicker => _variants.Count > 1 && !HasLanguagePicker;

    [ObservableProperty] public partial ModelVariantItem? SelectedVariant { get; set; }

    /// <summary>
    /// The TinyASR card has one picker, for the language, instead of the variant and language pickers. Its
    /// list never changes, so a picker bound to it keeps its selection through every reload.
    /// </summary>
    public IReadOnlyList<TinyAsrLanguage> Languages => HasLanguagePicker ? ModelLanguageSupport.TinyAsrLanguages : [];
    public bool HasLanguagePicker => Key == ModelFamilyCatalog.TinyAsr;
    public string LanguagePickerAccessibleName => $"{FamilyLabel} language";

    /// <summary>The language shown. Setting it is the user's choice; <see cref="SelectedVariant"/> follows it.</summary>
    public TinyAsrLanguage? SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            // A picker clears its selection while it is built or torn down. That is not a choice.
            if (value is null || value == _selectedLanguage || !Languages.Contains(value)) return;
            ShowLanguage(value);
            _languageChosen(this, value);
        }
    }

    private void ShowLanguage(TinyAsrLanguage language)
    {
        _selectedLanguage = language;
        SelectedVariant = _byId[language.ModelId];
        OnPropertyChanged(nameof(SelectedLanguage));
    }

    /// <summary>
    /// A single-variant family has nothing to choose between, so the card shows that model's own
    /// summary in the header and does not repeat it under the (absent) picker.
    /// </summary>
    public string FamilySummary => _matchingOptions ?? (HasVariantPicker || HasLanguagePicker
        ? _descriptor.Summary
        : SelectedVariant?.Summary ?? _descriptor.Summary);

    public string VariantDescription => HasVariantPicker ? SelectedVariant?.Summary ?? "" : "";
    public bool HasVariantDescription => !string.IsNullOrWhiteSpace(VariantDescription);

    public string VariantPickerAccessibleName => $"{FamilyLabel} variant";

    /// <summary>
    /// One picker per card, so the automation id has to be per family rather than one id shared
    /// by every card in the list.
    /// </summary>
    public string VariantPickerAutomationId => $"ModelVariantPicker_{Key}";
    public string LanguagePickerAutomationId => $"ModelLanguagePicker_{Key}";
    public string CardAutomationId => $"ModelCard_{Key}";
    public string VendorAccessibleName => $"{VendorLabel} model family";

    public string AccessibleName
    {
        get
        {
            var variant = SelectedVariant;
            if (variant is null) return FamilyLabel;
            var name = _selectedLanguage?.Label ?? variant.DisplayName;
            return string.IsNullOrWhiteSpace(variant.StatusChipLabel)
                ? $"{FamilyLabel}. {name}."
                : $"{FamilyLabel}. {name}. {variant.StatusChipLabel}.";
        }
    }

    private string? _matchingOptions;

    // Explain why a family appears even when its picker still shows a different variant.
    // Keep the picker and the actions on the card tied to the user's actual selection.
    internal bool ApplySearch(ModelSearch search)
    {
        var matches = search.IsEmpty
            ? _variants
            : _variants.Where(variant => search.Matches(FamilyLabel, variant.Model)).ToList();
        string? caption = null;
        if (matches.Count > 0 && matches.Count < _variants.Count)
        {
            var label = HasLanguagePicker
                ? (matches.Count == 1 ? "Matching language pack" : "Matching language packs")
                : (matches.Count == 1 ? "Matching variant" : "Matching variants");
            caption = $"{label} · {string.Join(", ", matches.Select(variant => variant.DisplayName))}";
        }
        SetProperty(ref _matchingOptions, caption, nameof(FamilySummary));
        return matches.Count > 0;
    }

    /// <summary>A picker can clear its selection when the search removes its card. The card comes back as it was.</summary>
    internal void RestoreSelection()
    {
        if (SelectedVariant is null && _lastVariant is { } last && _variants.Contains(last)) SelectedVariant = last;
    }

    partial void OnSelectedVariantChanged(ModelVariantItem? value)
    {
        if (value is not null) _lastVariant = value;
        OnPropertyChanged(nameof(FamilySummary));
        OnPropertyChanged(nameof(VariantDescription));
        OnPropertyChanged(nameof(HasVariantDescription));
        OnPropertyChanged(nameof(AccessibleName));
    }

    /// <returns>How long until a finished download's progress should be hidden, or zero.</returns>
    internal TimeSpan Update(
        IReadOnlyList<TranscriptionModelSnapshot> snapshots,
        string? activeId,
        MuesliSettings settings,
        ModelPreparation? preparation,
        bool resetSelection)
    {
        var linger = TimeSpan.Zero;
        var rebuilt = new List<ModelVariantItem>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            if (!_byId.TryGetValue(snapshot.Model.Id, out var variant))
            {
                variant = new ModelVariantItem(snapshot.Model);
                _byId[snapshot.Model.Id] = variant;
            }

            var variantLinger = variant.Update(
                snapshot,
                isActive: Matches(snapshot.Model.Id, activeId) &&
                          snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected,
                isSelectedForDictation: Matches(snapshot.Model.Id, settings.DictationModelId),
                isSelectedForMeetings: Matches(snapshot.Model.Id, settings.FinalMeetingModelId),
                Matches(snapshot.Model.Id, preparation?.ModelId) ? preparation : null);
            if (variantLinger > linger) linger = variantLinger;
            rebuilt.Add(variant);
        }

        var membershipChanged = !_variants.SequenceEqual(rebuilt);
        _variants = rebuilt;
        RestoreSelection();
        if (membershipChanged)
        {
            OnPropertyChanged(nameof(Variants));
            OnPropertyChanged(nameof(HasVariantPicker));
        }

        if (HasLanguagePicker)
        {
            // The language in use comes first, then the one last chosen. Later reloads keep what is shown.
            var modelId = resetSelection || _selectedLanguage is null
                ? _variants.FirstOrDefault(variant => Matches(variant.Id, activeId))?.Id ?? settings.TinyAsrModelId
                : _selectedLanguage.ModelId;
            // For a model with two languages, the saved one is what will be transcribed. Chat can change it too.
            var code = ModelLanguageSupport.Normalize(
                TranscriptionModelCatalog.GetRequired(modelId), settings.ModelLanguages.GetValueOrDefault(modelId));
            ShowLanguage(Languages.First(language => language.ModelId == modelId && language.Code == code));
            OnPropertyChanged(nameof(AccessibleName));
        }
        else if (resetSelection || SelectedVariant is null || !_variants.Contains(SelectedVariant))
        {
            SelectedVariant = ChooseVariant(activeId);
        }
        else
        {
            // The selected variant's own state may have changed under it (progress, a failure,
            // a new active model) without the identity changing.
            OnPropertyChanged(nameof(FamilySummary));
            OnPropertyChanged(nameof(VariantDescription));
            OnPropertyChanged(nameof(HasVariantDescription));
            OnPropertyChanged(nameof(AccessibleName));
        }

        return linger;
    }

    private ModelVariantItem? ChooseVariant(string? activeId)
    {
        if (_variants.Count == 0) return null;
        return _variants.FirstOrDefault(variant => Matches(variant.Id, activeId))
               ?? _variants.FirstOrDefault(variant => Matches(variant.Id, _descriptor.DefaultModelId))
               ?? _variants.FirstOrDefault(variant => variant.IsReady)
               ?? _variants[0];
    }

    private static bool Matches(string id, string? other) =>
        !string.IsNullOrWhiteSpace(other) && string.Equals(id, other, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One catalog entry as the card presents it. Mutable and observable so the card can be updated
/// in place; every value is read from the real <see cref="TranscriptionModelSnapshot"/>.
/// </summary>
public sealed partial class ModelVariantItem : ObservableObject
{
    private readonly TranscriptionModelDefinition _model;

    public ModelVariantItem(TranscriptionModelDefinition model)
    {
        _model = model;
        Id = model.Id;
        DisplayName = model.DisplayName;
        Summary = model.Summary;
        Languages = model.Languages;
        SizeLabel = model.SizeLabel;
        SelectedLanguageCode = ModelLanguageSupport.Normalize(model, TranscriptionLanguageSelection.Resolve(model));
    }

    internal TranscriptionModelDefinition Model => _model;

    public string Id { get; }
    public string DisplayName { get; }
    public string Summary { get; }
    public string Languages { get; }
    public string SizeLabel { get; }

    /// <summary>The languages this model's runtime genuinely accepts (English-only, automatic, or a list).</summary>
    public IReadOnlyList<ModelLanguageOption> LanguageOptions => ModelLanguageSupport.OptionsFor(_model);
    /// <summary>False for TinyASR, whose card has its own language picker.</summary>
    public bool IsLanguageSelectable => _model.Kind != NativeAsrModelKind.TinyAsr && ModelLanguageSupport.IsSelectable(_model);
    public string LanguageAccessibleName => $"{DisplayName} language";

    [ObservableProperty] public partial string SelectedLanguageCode { get; private set; }

    public string SelectedLanguageLabel => ModelLanguageSupport.LabelFor(_model, SelectedLanguageCode);

    partial void OnSelectedLanguageCodeChanged(string value) => OnPropertyChanged(nameof(SelectedLanguageLabel));

    /// <summary>Updates the shown choice after a persisted language change.</summary>
    public void ApplyLanguage(string code) => SelectedLanguageCode = ModelLanguageSupport.Normalize(_model, code);

    public TranscriptionModelStatus Status { get; private set; }
    public string StatusText { get; private set; } = "";
    public string DiskSize { get; private set; } = "";
    public bool HasFilesOnDisk { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsSelectedForDictation { get; private set; }
    public bool IsSelectedForMeetings { get; private set; }
    public bool IsBusy { get; private set; }
    public bool CanPrepare { get; private set; }
    public bool CanPause { get; private set; }
    public bool CanDelete { get; private set; }
    public bool IsReady { get; private set; }
    public bool CanSetActive { get; private set; }

    /// <summary>The latest transfer state from the app-scoped lifecycle; null before any download.</summary>
    public ModelDownloadSnapshot? Download { get; private set; }

    /// <summary>Set by Pause until the operation ends, so the button reads "Pausing…" meanwhile.</summary>
    public bool IsPausing { get; private set; }

    public bool IsPaused { get; private set; }
    public bool IsFailed { get; private set; }

    // A completed download keeps its full bar for a moment, as on macOS.
    internal static readonly TimeSpan CompletionLinger = TimeSpan.FromSeconds(1.5);
    private ModelPreparation? _preparation;
    private ModelDownloadSnapshot? _completedDownload;
    private long _completedAt;

    public bool IsSelectedForAnyRole => IsSelectedForDictation || IsSelectedForMeetings;

    public string DownloadLabel => SizeLabel.Contains('·')
        ? SizeLabel[..SizeLabel.IndexOf('·')].Trim()
        : SizeLabel;

    public string InstalledLabel => string.IsNullOrWhiteSpace(DiskSize) || DiskSize == "0 B"
        ? string.Empty
        : $"Installed · {DiskSize}";
    public bool HasInstalledSize => !string.IsNullOrWhiteSpace(InstalledLabel);
    /// <summary>Download size, plus what is on disk once installed, as one caption.</summary>
    public string SizeCaption => HasInstalledSize ? $"{DownloadLabel} · {DiskSize} on disk" : DownloadLabel;
    public bool HasLanguages => !string.IsNullOrWhiteSpace(Languages);

    private bool IsLingering => _completedDownload is not null &&
                                System.Diagnostics.Stopwatch.GetElapsedTime(_completedAt) < CompletionLinger;

    /// <summary>The transfer the status block describes: live, paused, or just finished.</summary>
    private ModelDownloadSnapshot? ShownDownload => IsLingering ? _completedDownload : Download;

    /// <summary>macOS shows the phase and file while working, the pause hint when paused.</summary>
    public bool ShowStatusBlock => IsBusy || IsPaused || IsLingering;

    public string StatusPrimary
    {
        get
        {
            if (IsLingering) return "Downloaded";
            // After the transfer (archive extraction, final checks) the lifecycle's own text says what is happening.
            if (IsPaused || Download is null || Download.Phase is ModelDownloadPhase.Ready or ModelDownloadPhase.Failed) return StatusText;
            if (Status == TranscriptionModelStatus.Verifying)
            {
                return Download.Phase == ModelDownloadPhase.Verifying && Download.CurrentFile is { } verifying
                    ? $"Verifying: {verifying}"
                    : StatusText;
            }

            return Download.CurrentFile is { } file
                ? $"{ModelDownloadFormatting.PhaseLabel(Download.Phase)}: {file}"
                : ModelDownloadFormatting.PhaseLabel(Download.Phase);
        }
    }

    /// <summary>"3 of 12 files · 312.0 MB / 640.0 MB · 328.0 MB left · 12.4 MB/s · 26s left".</summary>
    public string StatusDetail => ShownDownload is { } download && ShowStatusBlock
        // The paused and finished states already say so in the primary line.
        ? ModelDownloadFormatting.DetailLine(download.Phase == ModelDownloadPhase.Downloading ? download : download with { Message = "" })
        : "";

    public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);

    /// <summary>Hidden while preparing (no transfer numbers yet), as on macOS.</summary>
    public bool ShowProgressBar => ShowStatusBlock && ShownDownload is not null;

    public double ProgressValue => IsLingering ? 100 : (ShownDownload?.Fraction ?? 0) * 100;

    public bool IsProgressIndeterminate => IsBusy && !IsLingering && ShownDownload?.Fraction is null;

    /// <summary>Paused bars stay still at the saved fraction.</summary>
    public bool ShowProgressPaused => IsPaused;

    public string PauseLabel => IsPausing ? "Pausing…" : "Pause";
    public bool IsPauseEnabled => CanPause && !IsPausing;

    public string FailureMessage => IsFailed ? StatusText : "";

    public bool HasActions => CanSetActive || CanPrepare || CanPause || CanDelete;

    /// <summary>The active dictation model is loading and running once, so the first dictation is fast.</summary>
    public bool ShowPreparingChip => IsActive && _preparation?.State == ModelPreparationState.Preparing;
    public bool ShowActiveChip => IsActive && !ShowPreparingChip;
    public bool ShowDownloadedChip =>
        !IsActive && !IsBusy && Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
    public bool ShowUnavailableChip =>
        !IsActive && !IsBusy && Status is TranscriptionModelStatus.RuntimeUnavailable;

    public string StatusChipLabel => ShowUnavailableChip
        ? "Unavailable"
        : ShowPreparingChip
            ? "Warming up…"
            : ShowActiveChip
                ? "Active"
                : ShowDownloadedChip
                    ? "Downloaded"
                    : "";

    /// <summary>
    /// Why an action the card does not offer is missing. Every branch is derived from the real
    /// snapshot, so the card never claims an operation is possible when the service refuses it,
    /// and never leaves a disabled-looking card unexplained. Failures have their own red line.
    /// </summary>
    public string StateNote => Status switch
    {
        TranscriptionModelStatus.RuntimeUnavailable =>
            "The on-device speech runtime is not available on this PC, so no model can be downloaded, verified, or deleted. " +
            StatusText,
        _ when IsActive && _preparation?.State == ModelPreparationState.Failed =>
            $"{DisplayName} could not be loaded. The next dictation tries again. If it still fails, choose another model, then delete this one and download it again.",
        _ when IsSelectedForAnyRole && HasFilesOnDisk && !CanDelete && !IsBusy =>
            $"In use for {SelectedRoleLabel}, so it can't be deleted. Choose another model for that first.",
        // The other format, or part of a download from an earlier session.
        TranscriptionModelStatus.Missing when _model.HasTwoFormats && CanDelete && !IsPaused =>
            $"Not ready to use, but its files still take up {DiskSize}. Delete them to free the space, or download the model to use it.",
        _ => ""
    };

    public bool HasStateNote => !string.IsNullOrWhiteSpace(StateNote);

    private string SelectedRoleLabel => IsSelectedForDictation && IsSelectedForMeetings
        ? "dictation and meetings"
        : IsSelectedForDictation
            ? "dictation"
            : "meetings";

    public string AccessibleName => string.IsNullOrWhiteSpace(StatusChipLabel)
        ? DisplayName
        : $"{DisplayName}. {StatusChipLabel}.";

    public override string ToString() => DisplayName;

    internal void MarkPausing()
    {
        IsPausing = true;
        OnPropertyChanged(nameof(IsPausing));
        OnPropertyChanged(nameof(PauseLabel));
        OnPropertyChanged(nameof(IsPauseEnabled));
    }

    /// <returns>How long the finished-download bar has left on screen, or zero.</returns>
    internal TimeSpan Update(
        TranscriptionModelSnapshot snapshot,
        bool isActive,
        bool isSelectedForDictation,
        bool isSelectedForMeetings,
        ModelPreparation? preparation)
    {
        var finishedDownload = IsBusy && Download is not null &&
                               snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
        if (finishedDownload)
        {
            _completedDownload = Download! with { Phase = ModelDownloadPhase.Ready, CompletedBytes = Download.TotalBytes ?? Download.CompletedBytes, CompletedFiles = Download.TotalFiles };
            _completedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        else if (snapshot.IsBusy)
        {
            _completedDownload = null;
        }

        Status = snapshot.Status;
        StatusText = snapshot.StatusText;
        DiskSize = snapshot.DiskSize;
        HasFilesOnDisk = snapshot.DiskSizeBytes > 0;
        IsActive = isActive;
        IsSelectedForDictation = isSelectedForDictation;
        IsSelectedForMeetings = isSelectedForMeetings;
        IsBusy = snapshot.IsBusy;
        _preparation = preparation;
        Download = snapshot.Download;
        IsPaused = !snapshot.IsBusy && snapshot.Download?.Phase == ModelDownloadPhase.Paused &&
                   snapshot.Status == TranscriptionModelStatus.Missing;
        IsFailed = !snapshot.IsBusy && snapshot.Status is TranscriptionModelStatus.Failed or TranscriptionModelStatus.DeletionFailed;
        if (!snapshot.IsBusy) IsPausing = false;
        // Download also resumes a paused or failed transfer.
        CanPrepare = snapshot.CanPrepare && snapshot.Status is TranscriptionModelStatus.Missing or TranscriptionModelStatus.Failed;
        // Only a transfer can pause; deletion and verification run to completion.
        CanPause = snapshot.CanCancel && snapshot.Status == TranscriptionModelStatus.Downloading;
        CanDelete = snapshot.CanDelete && !(isSelectedForDictation || isSelectedForMeetings);
        IsReady = snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
        CanSetActive = !isActive && IsReady;
        ApplyLanguage(TranscriptionLanguageSelection.Resolve(_model));
        OnPropertyChanged(string.Empty);

        return IsLingering
            ? CompletionLinger - System.Diagnostics.Stopwatch.GetElapsedTime(_completedAt)
            : TimeSpan.Zero;
    }
}
