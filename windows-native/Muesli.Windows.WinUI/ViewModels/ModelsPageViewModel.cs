using System.Collections.ObjectModel;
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
    private const int MeetingCategory = 1;
    public const int CleanupCategory = 2;

    private bool _disposed;
    private int _reloadQueued;
    private int _lingerReloadScheduled;
    private readonly WinUiModelsContext _models;
    private readonly WinUiSettingsContext _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppDialogService _dialogs;
    private readonly ModelLanguageSearch _languageSearch = new(TranscriptionModelCatalog.Models);
    private readonly Dictionary<string, ModelVariantItem> _variants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModelFamilyCardItem> _families = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModelFamilyCardItem> _matches = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ModelFamilyCardItem> _familyOrder = [];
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
        CleanupModelOperations.Shared.Changed += OnCleanupActivityChanged;
        _models.CudaPack.Changed += OnCudaPackChanged;
        Reload();
        if (_models.CudaPack.State.IsRunning) ShowCudaPack();
    }

    public event Action<string>? Announced;

    /// <summary>
    /// Persists a per-model language choice and updates the live selection. Pooled native clients
    /// observe the change and rebuild their recognizer before the next transcription.
    /// </summary>
    public void SetLanguage(ModelVariantItem? item, string? code)
    {
        if (item is null || !TranscriptionModelCatalog.TryGet(item.Id, out var model)) return;
        var normalized = ModelLanguageSupport.Normalize(model, code);
        var settings = _settings.Load();
        // A Bodhan language applies to both precisions of that model, like its output setting, so
        // switching INT8/FP16 keeps it.
        var ids = model.Kind is NativeAsrModelKind.Bodhan or NativeAsrModelKind.CohereNano or NativeAsrModelKind.CohereTranscribe2
            ? TranscriptionModelCatalog.Models
                .Where(other => ModelFamilyCatalog.KeyFor(other) == ModelFamilyCatalog.KeyFor(model))
                .Select(other => other.Id)
                .ToArray()
            : [model.Id];
        var map = new Dictionary<string, string>(settings.ModelLanguages, StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids) map[id] = normalized;
        if (!TrySave(() => _settings.Save(settings with { ModelLanguages = map }))) return;
        foreach (var id in ids) _variants[id].ApplyLanguage(normalized);
        Announced?.Invoke($"{model.DisplayName} language set to {ModelLanguageSupport.LabelFor(model, normalized)}.");
    }

    /// <summary>macOS bodhan_output_mode: one saved preference shared by both Bodhan Flex variants.</summary>
    public void SetBodhanOutput(ModelVariantItem? item, string? code)
    {
        if (item is null) return;
        var normalized = BodhanModels.NormalizeOutputMode(code);
        var settings = _settings.Load();
        if (!TrySave(() => _settings.Save(settings with { BodhanOutputMode = normalized }))) return;
        foreach (var variant in _variants.Values) variant.ApplyOutput(normalized);
        Announced?.Invoke($"Bodhan Flex output set to {item.SelectedOutputLabel}.");
    }

    public ObservableCollection<object> Items { get; } = [];
    public ObservableCollection<object> ExperimentalItems { get; } = [];
    [ObservableProperty] public partial bool IsExperimentalOpen { get; set; }
    [ObservableProperty] public partial int CategoryIndex { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string MatchCountLabel { get; private set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    /// <summary>
    /// What the status bar is actually reporting. A running operation and a cancellation used to
    /// render with the Success severity's green tick, which claims an outcome that has not
    /// happened; the page maps this to the InfoBar severity instead.
    /// </summary>
    [ObservableProperty] public partial ModelStatusTone StatusTone { get; private set; } = ModelStatusTone.Informational;

    public bool IsCleanupCategory => CategoryIndex == CleanupCategory;
    public bool IsMeetingCategory => CategoryIndex == MeetingCategory;
    public bool HasSearchText => SearchText.Length > 0;
    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);
    public string SearchAccessibleName => IsMeetingCategory
        ? "Search meeting models by name or input language"
        : "Search dictation models by name or input language";

    partial void OnCategoryIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsCleanupCategory));
        OnPropertyChanged(nameof(IsMeetingCategory));
        OnPropertyChanged(nameof(SearchAccessibleName));
        _resetVariantSelection = true;
        Reload();
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        OnPropertyChanged(nameof(IsSearching));
        ShowCards();
    }

    [RelayCommand]
    private void SetActive(ModelVariantItem? item)
    {
        if (item is null || !item.IsReady) return;
        if (!TrySave(() => _models.SetActive(item.Id, forMeetings: IsMeetingCategory))) return;
        Reload();
        Announced?.Invoke($"{item.DisplayName} is now active for {(IsMeetingCategory ? "meetings" : "dictation")}.");
    }

    /// <summary>
    /// Download, and resume after a pause or failure: the engine keeps verified files and partial
    /// bytes, so there is no separate Retry. Progress is not read from this call; the app-scoped
    /// lifecycle raises ModelChanged and the card reads the latest snapshot. Several cards may
    /// download at once, so the command allows concurrent executions.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PrepareAsync(ModelVariantItem? item)
    {
        if (item is null) return;
        try
        {
            await _models.PrepareAsync(item.Id, null, CancellationToken.None);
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

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DeleteAsync(ModelVariantItem? item)
    {
        if (item is null || item.IsSelectedForAnyRole) return;
        // macOS ModelsView wording.
        var choice = await _dialogs.ConfirmAsync(
            "The downloaded model files will be removed from this PC. You can download the model again later.",
            $"Delete \"{item.DisplayName}\"?");
        if (choice != AppDialogChoice.Primary) return;
        item.IsDeleting = true;
        try
        {
            await _models.DeleteAsync(item.Id, CancellationToken.None);
            Announced?.Invoke($"{item.DisplayName} was deleted.");
        }
        catch (Exception exception)
        {
            Announced?.Invoke($"Couldn’t delete {item.DisplayName}: {exception.Message}");
        }
        finally
        {
            item.IsDeleting = false;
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
        if (IsCleanupCategory)
        {
            ReloadCleanup();
            return;
        }

        var settings = _models.Settings;
        var activeId = IsMeetingCategory ? settings.FinalMeetingModelId : settings.DictationModelId;
        var snapshots = _models.Snapshots();
        var linger = TimeSpan.Zero;
        // Meetings load their model when a recording starts.
        var preparation = IsMeetingCategory ? null : _models.Preparation;
        foreach (var snapshot in snapshots)
        {
            if (!_variants.TryGetValue(snapshot.Model.Id, out var variant))
            {
                _variants[snapshot.Model.Id] = variant = new ModelVariantItem(snapshot.Model);
            }

            var variantLinger = variant.Update(snapshot, activeId, settings.DictationModelId, settings.FinalMeetingModelId, IsMeetingCategory,
                ModelFamilyCardItem.Matches(snapshot.Model.Id, preparation?.ModelId) ? preparation : null);
            if (variantLinger > linger) linger = variantLinger;
        }

        var recommendedKey = ModelFamilyCatalog.KeyFor(TranscriptionModelCatalog.RecommendedOnThisPc);
        var ordered = new List<ModelFamilyCardItem>();
        foreach (var group in snapshots.GroupBy(snapshot => ModelFamilyCatalog.KeyFor(snapshot.Model))
            .OrderByDescending(group => group.Key == recommendedKey))
        {
            if (!_families.TryGetValue(group.Key, out var family))
            {
                _families[group.Key] = family = new ModelFamilyCardItem(ModelFamilyCatalog.Describe(group.Key, group.First().Model));
            }

            family.Show(group.Select(snapshot => _variants[snapshot.Model.Id]).ToList(), activeId, _resetVariantSelection);
            ordered.Add(family);
        }

        _resetVariantSelection = false;
        _familyOrder = ordered;
        ShowCards();
        if (linger > TimeSpan.Zero) ScheduleReload(linger);
    }

    private void ShowCards()
    {
        if (_disposed || IsCleanupCategory) return;
        var cards = IsSearching ? MatchingCards() : _familyOrder.Where(family => !family.IsExperimental).ToList();
        MatchCountLabel = IsSearching ? ModelLanguageSearch.CountLabel(cards.Count) : "";
        MeetingBrowser.Sync(Items, cards);
        MeetingBrowser.Sync(ExperimentalItems, _familyOrder.Where(family => family.IsExperimental).ToList());
    }

    private IReadOnlyList<ModelFamilyCardItem> MatchingCards()
    {
        var cards = new List<ModelFamilyCardItem>();
        foreach (var result in _languageSearch.Search(SearchText))
        {
            var id = result.Model.Id;
            if (!_matches.TryGetValue(id, out var card))
            {
                _matches[id] = card = new ModelFamilyCardItem(ModelFamilyCatalog.DescribeModel(result.Model));
            }

            card.Show([_variants[id]], id, resetSelection: false);
            card.MatchingLanguages = string.Join(", ", result.MatchingLanguages);
            cards.Add(card);
        }

        return cards;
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

    private void ShowStatus(string message, ModelStatusTone tone = ModelStatusTone.Success)
    {
        if (_disposed) return;
        StatusMessage = message;
        StatusTone = tone;
        IsStatusOpen = true;
    }

    private bool TrySave(Action save)
    {
        try
        {
            save();
            return true;
        }
        catch (Exception exception) when (WinUiSettingsContext.IsSaveFailure(exception))
        {
            ShowStatus(exception.Message, ModelStatusTone.Error);
            return false;
        }
    }

    // Lifecycle events arrive once per download/verification progress tick. Keep at most one
    // reload queued; it reads the latest state when it runs, so coalescing loses no update.
    private void OnModelChanged(object? sender, string modelId) => QueueReload();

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
        CleanupModelOperations.Shared.Changed -= OnCleanupActivityChanged;
        _models.CudaPack.Changed -= OnCudaPackChanged;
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
    public static string KeyFor(TranscriptionModelDefinition model) => model.Kind switch
    {
        NativeAsrModelKind.Parakeet or NativeAsrModelKind.ParakeetTransducer => "parakeet",
        NativeAsrModelKind.Whisper => "whisper",
        NativeAsrModelKind.SenseVoice => "sensevoice",
        NativeAsrModelKind.Qwen3Asr => "qwen3-asr",
        NativeAsrModelKind.CohereTranscribe => "cohere-transcribe",
        NativeAsrModelKind.CohereNano or NativeAsrModelKind.CohereTranscribe2 => "cohere-nano",
        NativeAsrModelKind.Bodhan => BodhanModels.IsFlex(model) ? "bodhan-flex" : "bodhan-core",
        _ => model.Id.ToLowerInvariant()
    };

    public static ModelFamilyDescriptor DescribeModel(TranscriptionModelDefinition model) =>
        Describe(KeyFor(model), model) with
        {
            Key = model.Id,
            Label = model.DisplayName,
            BadgeLabel = model.Id == TranscriptionModelCatalog.RecommendedOnThisPc.Id ? "Recommended" : ""
        };

    public static ModelFamilyDescriptor Describe(string key, TranscriptionModelDefinition first) => key switch
    {
        "parakeet" => new ModelFamilyDescriptor(
            key,
            "Parakeet Family",
            "NVIDIA",
            "",
            "The most responsive choices for everyday dictation, with multilingual and English-only options.",
            "",
            "parakeet-unified-en-int8",
            "nvidia-logo"),
        "whisper" => new ModelFamilyDescriptor(
            key,
            "Whisper",
            "OpenAI",
            "",
            "Dependable alternatives when you prefer Whisper's transcription style or need broader multilingual coverage.",
            "Default: Small",
            "whisper-small-en",
            "openai-logo"),
        "sensevoice" or "qwen3-asr" => new ModelFamilyDescriptor(key, first.DisplayName, "Alibaba", "", "", "", first.Id, "qwen-logo", IsExperimental: true),
        "cohere-transcribe" => new ModelFamilyDescriptor(key, "Cohere Transcribe", "Cohere", "", "", "", first.Id, "cohere-logo"),
        "cohere-nano" => new ModelFamilyDescriptor(
            key,
            "Cohere Nano",
            "Cohere",
            "",
            "Cohere Transcribe 2.0 Nano: a small, fast model for 14 languages. Pick the language you speak, or Auto-detect.",
            KeyFor(TranscriptionModelCatalog.RecommendedOnThisPc) == key ? "Recommended" : "",
            TranscriptionModelCatalog.RecommendedModelId,
            "cohere-logo"),
        // macOS bodhanCard uses bodhan-logo; the glyph is only the fallback.
        "bodhan-core" => new ModelFamilyDescriptor(
            key,
            "Bodhan Core",
            "Bodhan AI / AI4Bharat",
            "\uE8C1",
            "Indian-language speech written in its own script, English words included. Pick the language you speak, or Auto-detect.",
            "",
            "bodhan-core-int8",
            "bodhan-logo"),
        "bodhan-flex" => new ModelFamilyDescriptor(
            key,
            "Bodhan Flex",
            "Bodhan AI / AI4Bharat",
            "\uE8C1",
            "For mixed-language dictation: your language in its own script with English words in Latin letters, or all native or all romanized. Also formats spoken numbers.",
            "",
            "bodhan-flex-int8",
            "bodhan-logo"),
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
    string LogoFile,
    bool IsExperimental = false);

/// <summary>
/// One card. Owns the family's variants and the variant the card is currently showing.
/// </summary>
public sealed partial class ModelFamilyCardItem : ObservableObject
{
    private readonly ModelFamilyDescriptor _descriptor;
    private IReadOnlyList<ModelVariantItem> _variants = [];

    internal ModelFamilyCardItem(ModelFamilyDescriptor descriptor) => _descriptor = descriptor;

    public string Key => _descriptor.Key;
    public string FamilyLabel => _descriptor.Label;
    public string VendorLabel => _descriptor.Vendor;
    public string VendorGlyph => _descriptor.Glyph;

    /// <summary>Repository-owned vendor mark filename (no extension), or "" for a neutral glyph.</summary>
    public string LogoFile => _descriptor.LogoFile;
    public bool IsExperimental => _descriptor.IsExperimental;
    public bool HasLogo => !string.IsNullOrWhiteSpace(LogoFile);
    /// <summary>macOS draws the OpenAI mark as a glyph in the text colour; other marks sit on a white tile.</summary>
    public bool UsesOpenAiGlyph => LogoFile == "openai-logo";
    public bool HasTileLogo => HasLogo && !UsesOpenAiGlyph;
    public string BadgeLabel => _descriptor.BadgeLabel;
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeLabel);

    public IReadOnlyList<ModelVariantItem> Variants => _variants;
    public bool HasVariantPicker => _variants.Count > 1;

    [ObservableProperty] public partial ModelVariantItem? SelectedVariant { get; set; }
    [ObservableProperty] public partial string MatchingLanguages { get; set; } = "";
    public bool HasMatchingLanguages => MatchingLanguages.Length > 0;
    public string MatchingLanguagesAccessibleName => $"Matching languages: {MatchingLanguages}";

    partial void OnMatchingLanguagesChanged(string value)
    {
        OnPropertyChanged(nameof(HasMatchingLanguages));
        OnPropertyChanged(nameof(MatchingLanguagesAccessibleName));
    }

    /// <summary>
    /// A single-variant family has nothing to choose between, so the card shows that model's own
    /// summary in the header and does not repeat it under the (absent) picker.
    /// </summary>
    public string FamilySummary => HasVariantPicker
        ? _descriptor.Summary
        : SelectedVariant?.Summary ?? _descriptor.Summary;

    public string VariantDescription => HasVariantPicker ? SelectedVariant?.Summary ?? "" : "";
    public bool HasVariantDescription => !string.IsNullOrWhiteSpace(VariantDescription);

    public string VariantPickerAccessibleName => $"{FamilyLabel} variant";

    /// <summary>
    /// One picker per card, so the automation id has to be per family rather than one id shared
    /// by every card in the list.
    /// </summary>
    public string VariantPickerAutomationId => $"ModelVariantPicker_{Key}";
    public string CardAutomationId => $"ModelCard_{Key}";
    public string VendorAccessibleName => $"{VendorLabel} model family";

    public string AccessibleName
    {
        get
        {
            var variant = SelectedVariant;
            if (variant is null) return FamilyLabel;
            return string.IsNullOrWhiteSpace(variant.StatusChipLabel)
                ? $"{FamilyLabel}. {variant.DisplayName}."
                : $"{FamilyLabel}. {variant.DisplayName}. {variant.StatusChipLabel}.";
        }
    }

    partial void OnSelectedVariantChanged(ModelVariantItem? value)
    {
        OnPropertyChanged(nameof(FamilySummary));
        OnPropertyChanged(nameof(VariantDescription));
        OnPropertyChanged(nameof(HasVariantDescription));
        OnPropertyChanged(nameof(AccessibleName));
    }

    internal void Show(IReadOnlyList<ModelVariantItem> variants, string? activeId, bool resetSelection)
    {
        if (!_variants.SequenceEqual(variants))
        {
            _variants = variants;
            OnPropertyChanged(nameof(Variants));
            OnPropertyChanged(nameof(HasVariantPicker));
        }

        if (resetSelection || SelectedVariant is null || !_variants.Contains(SelectedVariant))
        {
            SelectedVariant = ChooseVariant(activeId);
        }

        OnPropertyChanged(nameof(AccessibleName));
    }

    private ModelVariantItem? ChooseVariant(string? activeId)
    {
        if (_variants.Count == 0) return null;
        return _variants.FirstOrDefault(variant => Matches(variant.Id, activeId))
               ?? _variants.FirstOrDefault(variant => Matches(variant.Id, _descriptor.DefaultModelId))
               ?? _variants.FirstOrDefault(variant => variant.IsReady)
               ?? _variants[0];
    }

    internal static bool Matches(string id, string? other) =>
        !string.IsNullOrWhiteSpace(other) && string.Equals(id, other, StringComparison.OrdinalIgnoreCase);
}

internal static class ModelTransferText
{
    public static string FileLine(ModelDownloadSnapshot transfer)
    {
        var phase = ModelDownloadFormatting.PhaseLabel(transfer.Phase);
        var file = transfer.CurrentFile?.Split('/', '\\')[^1];
        return string.IsNullOrEmpty(file) ? phase : $"{phase}: {file}";
    }

    public static string Detail(ModelDownloadSnapshot transfer) => ModelDownloadFormatting.DetailLine(
        transfer.Phase == ModelDownloadPhase.Downloading ? transfer : transfer with { Message = "" });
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
        SizeLabel = model.SizeLabel;
        SelectedLanguageCode = ModelLanguageSupport.Normalize(model, TranscriptionLanguageSelection.Resolve(model));
        Coverage = ModelLanguageCoverage.For(model);
        LanguageOptions = ModelLanguageSupport.OptionsFor(model);
    }

    public ModelLanguageCoverage Coverage { get; }
    public bool HasInlineLanguages => Coverage.Inline.Length > 0;
    public bool HasLanguageList => Coverage.List.Length > 0;
    public bool HasDialects => Coverage.Dialects.Length > 0;

    public string Id { get; }
    public string DisplayName { get; }
    public string Summary { get; }
    public string SizeLabel { get; }

    /// <summary>The languages this model's runtime genuinely accepts (English-only, automatic, or a list).</summary>
    public IReadOnlyList<ModelLanguageOption> LanguageOptions { get; }
    public bool IsLanguageSelectable => ModelLanguageSupport.IsSelectable(_model);
    public string LanguageAccessibleName => $"{DisplayName} language";

    [ObservableProperty] public partial string SelectedLanguageCode { get; private set; }

    public string SelectedLanguageLabel => ModelLanguageSupport.LabelFor(_model, SelectedLanguageCode);

    partial void OnSelectedLanguageCodeChanged(string value) => OnPropertyChanged(nameof(SelectedLanguageLabel));
    partial void OnSelectedOutputCodeChanged(string value) => OnPropertyChanged(nameof(SelectedOutputLabel));

    /// <summary>Updates the shown choice after a persisted language change.</summary>
    public void ApplyLanguage(string code) => SelectedLanguageCode = ModelLanguageSupport.Normalize(_model, code);

    private static readonly IReadOnlyList<ModelLanguageOption> BodhanOutputs =
    [
        new("native", "Native"),
        new("mixed", "Mixed"),
        new("romanized", "Romanized")
    ];

    /// <summary>Bodhan Flex's output script; Core always writes native script.</summary>
    public IReadOnlyList<ModelLanguageOption> OutputOptions => BodhanOutputs;
    public bool IsOutputSelectable => _model.Kind == NativeAsrModelKind.Bodhan && BodhanModels.IsFlex(_model);
    public string OutputAccessibleName => $"{DisplayName} output";

    [ObservableProperty] public partial string SelectedOutputCode { get; private set; } = BodhanModels.OutputModeSetting;

    public string SelectedOutputLabel => BodhanOutputs.FirstOrDefault(option => option.Code == SelectedOutputCode)?.Label ?? SelectedOutputCode;

    public void ApplyOutput(string code) => SelectedOutputCode = BodhanModels.NormalizeOutputMode(code);

    /// <summary>The Indic Open Model License §2 notice, shown on the model's own card.</summary>
    public string AttributionNotice => _model.Kind == NativeAsrModelKind.Bodhan ? BodhanModels.AttributionNotice(_model) : "";
    public bool HasAttributionNotice => AttributionNotice.Length > 0;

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

    [ObservableProperty] public partial bool IsDeleting { get; set; }

    partial void OnIsDeletingChanged(bool value) => OnPropertyChanged(string.Empty);

    public string DeleteLabel => $"Delete {DisplayName}";
    public string ActivateLabel { get; private set; } = "";
    public bool IsCompatible { get; private set; } = true;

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

    public string DownloadLabel => _model.DownloadLabel;

    public string InstalledLabel => string.IsNullOrWhiteSpace(DiskSize) || DiskSize == "0 B"
        ? string.Empty
        : $"Installed · {DiskSize}";
    public bool HasInstalledSize => !string.IsNullOrWhiteSpace(InstalledLabel);
    /// <summary>Download size, plus what is on disk once installed, as one caption.</summary>
    public string SizeCaption => HasInstalledSize ? $"{DownloadLabel} · {DiskSize} on disk" : DownloadLabel;

    private bool IsLingering => _completedDownload is not null &&
                                System.Diagnostics.Stopwatch.GetElapsedTime(_completedAt) < CompletionLinger;

    /// <summary>The transfer the status block describes: live, paused, or just finished.</summary>
    private ModelDownloadSnapshot? ShownDownload => IsLingering ? _completedDownload : Download;

    /// <summary>macOS shows the phase and file while working, the pause hint when paused.</summary>
    public bool ShowStatusBlock => !IsDeleting && (IsBusy || IsPaused || IsLingering);

    public string StatusPrimary
    {
        get
        {
            if (IsLingering) return "Downloaded";
            // After the transfer (archive extraction, final checks) the lifecycle's own text says what is happening.
            if (IsPaused || Download is null || Download.Phase is ModelDownloadPhase.Ready or ModelDownloadPhase.Failed) return StatusText;
            if (Status == TranscriptionModelStatus.Verifying)
            {
                return Download.Phase == ModelDownloadPhase.Verifying && Download.CurrentFile is not null
                    ? ModelTransferText.FileLine(Download)
                    : StatusText;
            }

            return ModelTransferText.FileLine(Download);
        }
    }

    /// <summary>"3 of 12 files · 312.0 MB / 640.0 MB · 328.0 MB left · 12.4 MB/s · 26s left".</summary>
    public string StatusDetail => ShownDownload is { } download && ShowStatusBlock ? ModelTransferText.Detail(download) : "";

    public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);

    /// <summary>Hidden while preparing (no transfer numbers yet), as on macOS.</summary>
    public bool ShowProgressBar => ShowStatusBlock && ShownDownload is not null;

    public double ProgressValue => IsLingering ? 100 : (ShownDownload?.Fraction ?? 0) * 100;

    public bool IsProgressIndeterminate => IsBusy && !IsLingering && ShownDownload?.Fraction is null;

    /// <summary>Paused bars stay still at the saved fraction.</summary>
    public bool ShowProgressPaused => IsPaused;

    public string PauseLabel => IsPausing ? "Pausing…" : "Pause";
    public bool IsPauseEnabled => CanPause && !IsPausing;

    public string FailureMessage => Status switch
    {
        _ when !IsFailed => "",
        TranscriptionModelStatus.DeletionFailed => $"Couldn’t delete {DisplayName}: {StatusText}",
        _ => StatusText
    };

    public bool HasActions => !IsDeleting && (CanSetActive || CanPrepare || CanPause || CanDelete);

    /// <summary>The active dictation model is loading and running once, so the first dictation is fast.</summary>
    public bool ShowPreparingChip => IsCompatible && IsActive && _preparation?.State == ModelPreparationState.Preparing;
    public bool ShowActiveChip => IsCompatible && IsActive && !ShowPreparingChip;
    public bool ShowDownloadedChip =>
        IsCompatible && !IsActive && !IsBusy && Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
    public bool ShowIncompatibleChip => !IsCompatible;

    public string StatusChipLabel => ShowIncompatibleChip
        ? "Incompatible"
        : ShowPreparingChip
            ? "Warming up…"
            : ShowActiveChip
                ? "Active"
                : ShowDownloadedChip
                    ? "Downloaded"
                    : "";

    public string IncompatibilityReason => IsCompatible
        ? ""
        : Status == TranscriptionModelStatus.RuntimeUnavailable
            ? $"The on-device speech runtime is not available on this PC. {StatusText}"
            : $"This variant {TranscriptionModelCatalog.UnsupportedOnThisPcMessage}";

    /// <summary>
    /// Why an action the card does not offer is missing. Every branch is derived from the real
    /// snapshot, so the card never claims an operation is possible when the service refuses it,
    /// and never leaves a disabled-looking card unexplained. Failures have their own red line.
    /// </summary>
    public string StateNote =>
        IsActive && IsCompatible && _preparation is { State: ModelPreparationState.Failed } failed
            ? failed.Failure is GpuDeviceLostException lost ? lost.Message
            : $"{DisplayName} could not be loaded. The next dictation tries again. If it still fails, choose another model, then delete this one and download it again."
            : IsSelectedForAnyRole && HasFilesOnDisk && !IsBusy
                ? $"In use for {SelectedRoleLabel}, so it can’t be deleted. Choose another model for that first."
                : "";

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
        string? activeId,
        string? dictationModelId,
        string? meetingModelId,
        bool forMeetings,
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
        IsReady = snapshot.Status is TranscriptionModelStatus.Ready or TranscriptionModelStatus.Selected;
        IsActive = IsReady && ModelFamilyCardItem.Matches(Id, activeId);
        IsSelectedForDictation = ModelFamilyCardItem.Matches(Id, dictationModelId);
        IsSelectedForMeetings = ModelFamilyCardItem.Matches(Id, meetingModelId);
        ActivateLabel = forMeetings ? "Use for meetings" : "Set Active";
        IsBusy = snapshot.IsBusy;
        _preparation = preparation;
        Download = snapshot.Download;
        IsPaused = !snapshot.IsBusy && snapshot.Download?.Phase == ModelDownloadPhase.Paused &&
                   snapshot.Status == TranscriptionModelStatus.Missing;
        IsFailed = !snapshot.IsBusy && snapshot.Status is TranscriptionModelStatus.Failed or TranscriptionModelStatus.DeletionFailed;
        if (!snapshot.IsBusy) IsPausing = false;
        // Download also resumes a paused or failed transfer.
        IsCompatible = snapshot.Status != TranscriptionModelStatus.RuntimeUnavailable && TranscriptionModelCatalog.IsSupportedOnThisPc(_model);
        CanPrepare = snapshot.CanPrepare && snapshot.Status is TranscriptionModelStatus.Missing or TranscriptionModelStatus.Failed;
        // Only a transfer can pause; deletion and verification run to completion.
        CanPause = snapshot.CanCancel && snapshot.Status == TranscriptionModelStatus.Downloading;
        CanDelete = snapshot.CanDelete && !IsSelectedForAnyRole;
        CanSetActive = IsReady && !IsActive;
        OnPropertyChanged(string.Empty);

        return IsLingering
            ? CompletionLinger - System.Diagnostics.Stopwatch.GetElapsedTime(_completedAt)
            : TimeSpan.Zero;
    }
}
