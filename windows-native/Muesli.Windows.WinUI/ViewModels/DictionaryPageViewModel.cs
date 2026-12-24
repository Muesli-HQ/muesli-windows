using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class DictionaryPageViewModel(
    WinUiLibraryContext library,
    WinUiSettingsContext settings,
    IFilePickerService filePickers,
    IAppDialogService dialogs) : ObservableObject
{
    /// <summary>macOS DictionaryRowMetrics.suggestionPageSize.</summary>
    private const int SuggestionPageSize = 10;
    private IReadOnlyList<DictionarySuggestion> _allSuggestions = [];
    private IReadOnlyList<DictionaryEntryRecord> _entries = [];
    private DictionaryEntryRecord? _original;
    private bool _loading;

    [ObservableProperty] public partial IReadOnlyList<DictionaryListItem> Items { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DictionarySuggestion> Suggestions { get; private set; } = [];
    [ObservableProperty] public partial bool SuggestionsEnabled { get; set; }
    [ObservableProperty] public partial string EditingId { get; private set; } = "";
    [ObservableProperty] public partial string Phrase { get; set; } = "";
    [ObservableProperty] public partial string Replacement { get; set; } = "";
    [ObservableProperty] public partial double MatchingThreshold { get; set; } = DictionaryEntryRecord.DefaultMatchingThreshold;
    [ObservableProperty] public partial DictionaryEntryKind EditingKind { get; private set; }
    [ObservableProperty] public partial bool IsAddingAlias { get; private set; }
    [ObservableProperty] public partial string PendingAlias { get; set; } = "";
    [ObservableProperty] public partial int SectionIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<DictionaryListItem> SectionItems { get; private set; } = [];
    [ObservableProperty] public partial DictionaryReviewItem? Review { get; private set; }
    [ObservableProperty] public partial string ReviewCountText { get; private set; } = "";
    [ObservableProperty] public partial bool IsImporting { get; private set; }
    [ObservableProperty] public partial bool IsExporting { get; private set; }
    [ObservableProperty] public partial string ValidationMessage { get; private set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial int SuggestionPage { get; private set; }
    [ObservableProperty] public partial string SuggestionRangeText { get; private set; } = "";
    [ObservableProperty] public partial bool HasPreviousPage { get; private set; }
    [ObservableProperty] public partial bool HasNextPage { get; private set; }

    public ObservableCollection<string> EditingAliases { get; } = [];

    public DictionaryEntryKind Section => SectionIndex == 1 ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary;
    public bool ShowsShortcuts => Section == DictionaryEntryKind.Shortcut;
    public bool HasSectionItems => SectionItems.Count > 0;
    public string AddLabel => ShowsShortcuts ? "Add shortcut" : "Add word";
    public string EmptyTitle => ShowsShortcuts ? "No shortcuts yet" : "No words yet";
    public string EmptyMessage => ShowsShortcuts
        ? "Add a spoken phrase and the text it should insert."
        : "Add a preferred spelling and any common mishearings.";
    public bool HasReview => Review is not null && !ShowsShortcuts;

    public bool IsEditingShortcut => EditingKind == DictionaryEntryKind.Shortcut;
    public bool IsNewEntry => _original is null;
    public string EditorTitle => (IsNewEntry, IsEditingShortcut) switch
    {
        (true, true) => "Add shortcut",
        (true, false) => "Add word",
        (false, true) => "Edit shortcut",
        _ => "Edit word"
    };
    public string PhraseLabel => IsEditingShortcut ? "Spoken phrase" : "Preferred spelling";
    public string AliasesLabel => IsEditingShortcut ? "Alternate spoken phrases" : "Common mishearings";
    public string AliasPlaceholder => IsEditingShortcut ? "Alternate spoken phrase" : "Misheard word or phrase";
    public bool IsDuplicateAlias => EditingAliases.Contains(PendingAlias.Trim(), StringComparer.OrdinalIgnoreCase);
    public string AliasMessage => IsDuplicateAlias ? "This alias is already listed." : "";
    public bool CanSaveEntry => !IsAddingAlias && Phrase.Trim().Length > 0 &&
        (!IsEditingShortcut || Replacement.Length > 0 || _original is { Replacement: "" });

    public bool HasItems => Items.Count > 0;
    /// <summary>
    /// Whether the editor should show its inline validation line. The page-level InfoBar still
    /// announces the same text, but at 720 DIP the editor sits below the list and off-screen from
    /// that bar, so a rejected Save had no visible cause next to the field that caused it.
    /// </summary>
    public bool HasValidationMessage => ValidationMessage.Length > 0;
    /// <summary>
    /// Corrections the monitor noticed and the user has not yet answered. Shown even with the
    /// switch off, as on macOS, so earlier suggestions can still be added or dismissed.
    /// </summary>
    public bool HasSuggestions => _allSuggestions.Count > 0;
    public bool HasSuggestionPages => _allSuggestions.Count > SuggestionPageSize;

    // P7-04. The slider's bounds are the matcher's own clamp, not a presentation choice:
    // DictionaryCorrectionService.ClampThreshold pins every stored value into this range.
    public double ThresholdMinimum => DictionaryCorrectionService.MinimumThreshold;
    public double ThresholdMaximum => DictionaryCorrectionService.MaximumThreshold;
    public string ThresholdHelp =>
        $"How close a spoken word must be to this spelling before Muesli replaces it, from {ThresholdMinimum:P0} " +
        $"to {ThresholdMaximum:P0}. Mishearings you list are always replaced, and shortcuts must match exactly.";

    public void Load() => Reload();

    public void Select(DictionaryListItem item)
    {
        Edit(_entries.FirstOrDefault(entry => entry.Id == item.Id));
        ValidationMessage = "";
        EditingId = item.Id;
        Phrase = item.Phrase;
        Replacement = item.Replacement;
        MatchingThreshold = item.MatchingThreshold;
    }

    private void Edit(DictionaryEntryRecord? original, DictionaryEntryKind kind = DictionaryEntryKind.Vocabulary)
    {
        _original = original;
        EditingKind = original?.Kind ?? kind;
        EditingAliases.Clear();
        foreach (var alias in original?.Aliases ?? []) EditingAliases.Add(alias);
        DiscardAlias();
        OnPropertyChanged(nameof(IsNewEntry));
        OnPropertyChanged(nameof(EditorTitle));
        NotifySaveState();
    }

    private void NotifySaveState() => OnPropertyChanged(nameof(CanSaveEntry));

    /// <summary>macOS saves the switch at once; turning it off stops any watch in progress.</summary>
    partial void OnSuggestionsEnabledChanged(bool value)
    {
        if (_loading) return;
        var current = settings.Load();
        if (current.EnableDictionaryCorrectionPrompts == value) return;
        try
        {
            settings.Save(current with { EnableDictionaryCorrectionPrompts = value });
        }
        catch (Exception exception)
        {
            Reject($"Could not save dictionary suggestions: {exception.Message}");
            _loading = true;
            SuggestionsEnabled = current.EnableDictionaryCorrectionPrompts;
            _loading = false;
        }
    }
    partial void OnItemsChanged(IReadOnlyList<DictionaryListItem> value) => OnPropertyChanged(nameof(HasItems));
    partial void OnValidationMessageChanged(string value) => OnPropertyChanged(nameof(HasValidationMessage));
    partial void OnPhraseChanged(string value)
    {
        ValidationMessage = "";
        NotifySaveState();
    }
    partial void OnReplacementChanged(string value) => NotifySaveState();
    partial void OnIsAddingAliasChanged(bool value) => NotifySaveState();
    partial void OnPendingAliasChanged(string value)
    {
        OnPropertyChanged(nameof(IsDuplicateAlias));
        OnPropertyChanged(nameof(AliasMessage));
        ConfirmAliasCommand.NotifyCanExecuteChanged();
    }
    partial void OnEditingKindChanged(DictionaryEntryKind value)
    {
        OnPropertyChanged(nameof(IsEditingShortcut));
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(PhraseLabel));
        OnPropertyChanged(nameof(AliasesLabel));
        OnPropertyChanged(nameof(AliasPlaceholder));
        NotifySaveState();
    }
    partial void OnSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(Section));
        OnPropertyChanged(nameof(ShowsShortcuts));
        OnPropertyChanged(nameof(AddLabel));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(HasReview));
        ApplySection();
    }
    partial void OnSectionItemsChanged(IReadOnlyList<DictionaryListItem> value) => OnPropertyChanged(nameof(HasSectionItems));
    partial void OnReviewChanged(DictionaryReviewItem? value) => OnPropertyChanged(nameof(HasReview));
    partial void OnEditingIdChanged(string value) => DeleteEntryCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void NewEntry() => StartNew(DictionaryEntryKind.Vocabulary);

    [RelayCommand]
    private void NewSectionEntry() => StartNew(Section);

    private void StartNew(DictionaryEntryKind kind)
    {
        Edit(null, kind);
        ValidationMessage = "";
        EditingId = "";
        Phrase = "";
        Replacement = "";
        MatchingThreshold = DictionaryEntryRecord.DefaultMatchingThreshold;
    }

    [RelayCommand]
    private void AddAlias() => IsAddingAlias = true;

    [RelayCommand(CanExecute = nameof(CanConfirmAlias))]
    private void ConfirmAlias()
    {
        if (!CanConfirmAlias()) return;
        EditingAliases.Add(PendingAlias.Trim());
        DiscardAlias();
    }

    private bool CanConfirmAlias() => PendingAlias.Trim().Length > 0 && !IsDuplicateAlias;

    [RelayCommand]
    private void DiscardAlias()
    {
        PendingAlias = "";
        IsAddingAlias = false;
    }

    [RelayCommand]
    private void RemoveAlias(string? alias)
    {
        if (alias is null) return;
        EditingAliases.Remove(alias);
        OnPendingAliasChanged(PendingAlias);
    }

    [RelayCommand]
    private void MoveToWords(DictionaryListItem? item)
    {
        if (item is null) return;
        library.SaveDictionary(DictionaryBook.MoveToWords(library.LoadDictionary(), item.Id));
        Reload();
    }

    [RelayCommand]
    private void DeleteItem(DictionaryListItem? item)
    {
        if (item is null) return;
        library.SaveDictionary(DictionaryBook.Remove(library.LoadDictionary(), item.Id));
        Reload();
    }

    [RelayCommand]
    private void AddReviewToShortcuts() => ResolveReview(addShortcut: true);

    [RelayCommand]
    private void AddReviewToWords() => ResolveReview(addShortcut: false);

    private void ResolveReview(bool addShortcut)
    {
        if (Review is not { } review) return;
        library.SaveDictionary(DictionaryBook.ResolveReview(library.LoadDictionary(), review.Id, addShortcut));
        Reload();
    }

    [RelayCommand]
    private void PreviousPage()
    {
        if (!HasPreviousPage) return;
        SuggestionPage--;
        ApplySuggestionPage();
    }

    [RelayCommand]
    private void NextPage()
    {
        if (!HasNextPage) return;
        SuggestionPage++;
        ApplySuggestionPage();
    }

    [RelayCommand]
    private void AcceptSuggestion(DictionarySuggestion? suggestion)
    {
        if (suggestion is null) return;
        // Same rules as the "Add correction?" card (macOS acceptDictionarySuggestion).
        var (updated, dictionary) = DictionarySuggestionLedger.Accept(settings.Load(), suggestion, library.LoadDictionary());
        if (dictionary is not null) library.SaveDictionary(dictionary);
        settings.Save(updated);
        Reload();
    }

    [RelayCommand]
    private void DismissSuggestion(DictionarySuggestion? suggestion)
    {
        if (suggestion is null) return;
        // Dismissing here is the card's Ignore: the correction is not offered again.
        settings.Save(DictionarySuggestionLedger.Ignore(settings.Load(), suggestion));
        Reload();
    }

    [RelayCommand]
    private void SaveEntry()
    {
        var phrase = Phrase.Trim();
        if (phrase.Length == 0)
        {
            Reject("Enter the word or phrase Muesli should recognize.");
            return;
        }
        if (!IsNewEntry && !IsEditingShortcut && Phrase == _original!.TargetWord) phrase = Phrase;

        var draft = new DictionaryEntryRecord
        {
            Id = _original?.Id ?? DictionaryExchangeService.NewId(),
            Phrase = phrase,
            Replacement = IsEditingShortcut ? ShortcutText() : Replacement.Trim(),
            MatchingThreshold = Math.Clamp(MatchingThreshold, ThresholdMinimum, ThresholdMaximum),
            Kind = EditingKind,
            Aliases = EditingAliases.ToList(),
            ImportSource = _original?.ImportSource,
            IsEnabled = _original?.IsEnabled ?? true
        };
        var result = DictionaryBook.Save(library.LoadDictionary(), draft, _original);
        if (result.Saved is not { } saved)
        {
            Reject(result.Error ?? DictionaryBook.ChangedElsewhere);
            return;
        }

        ValidationMessage = "";
        IsStatusOpen = false;
        library.SaveDictionary(result.Entries);
        Reload();
        Select(DictionaryListItem.From(_entries.FirstOrDefault(entry => entry.Id == saved.Id) ?? saved));
    }

    private string ShortcutText() =>
        _original is { } original && original.Replacement.Trim() == Replacement ? original.Replacement : Replacement;

    /// <summary>macOS removes the word straight away, without a confirmation.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteEntry))]
    private void DeleteEntry()
    {
        if (!CanDeleteEntry()) return;
        library.SaveDictionary(DictionaryBook.Remove(library.LoadDictionary(), EditingId));
        NewEntry();
        Reload();
    }

    [RelayCommand]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        string message;
        try
        {
            var picked = await filePickers.PickSaveFileAsync(
                new FilePickerRequest("Export Muesli Dictionary", [".json"], "muesli-dictionary.json"),
                cancellationToken);
            if (picked is null) return;
            IsExporting = true;
            var entries = _entries;
            await Task.Run(() => DictionaryExchangeService.Export(picked.Path, entries), cancellationToken);
            message = $"Exported {entries.Count} dictionary entries.";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            message = $"Could not export the dictionary. {exception.Message}";
        }
        finally
        {
            IsExporting = false;
        }
        await dialogs.ShowInfoAsync(message, "Dictionary", CancellationToken.None);
    }

    /// <summary>macOS merges the file straight in (new words added, matching words updated) and reports the counts.</summary>
    [RelayCommand]
    private async Task ImportAsync(CancellationToken cancellationToken)
    {
        string message;
        try
        {
            var picked = await filePickers.PickOpenFileAsync(
                new FilePickerRequest("Import Muesli Dictionary", [".json"]),
                cancellationToken);
            if (picked is null) return;
            IsImporting = true;
            var imported = await Task.Run(() => DictionaryExchangeService.Read(picked.Path), cancellationToken);
            var merge = DictionaryExchangeService.Merge(imported, library.LoadDictionary());
            if (merge.Added + merge.Updated == 0)
            {
                message = imported.Count == 0
                    ? "The selected dictionary did not contain any entries."
                    : "All dictionary entries were already present.";
            }
            else
            {
                library.SaveDictionary(merge.Entries);
                NewEntry();
                Reload();
                message = $"Imported {merge.Added} new, updated {merge.Updated}" +
                          (merge.Skipped > 0 ? $", skipped {merge.Skipped}" : "") + " dictionary entries.";
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            message = $"Could not import the dictionary. {exception.Message}";
        }
        finally
        {
            IsImporting = false;
        }
        await dialogs.ShowInfoAsync(message, "Dictionary", CancellationToken.None);
    }

    /// <summary>Re-reads entries and suggestions, for example after a prompt added one elsewhere.</summary>
    public void Reload()
    {
        // macOS lists every word, in the order they were added.
        var stored = library.LoadDictionary();
        _entries = DictionaryExchangeService.GroupSpellingPairs(stored);
        Items = _entries.Select(DictionaryListItem.From).ToList();
        ApplySection();
        var reviews = DictionaryBook.Reviews(stored);
        Review = reviews.Count == 0 ? null : new DictionaryReviewItem(reviews[0].Id, reviews[0].Phrase.Trim(), reviews[0].Replacement);
        ReviewCountText = reviews.Count > 1 ? $"{reviews.Count} to review" : "";
        RefreshSuggestions(settings.Load());
    }

    /// <summary>
    /// Picks up suggestions the correction monitor saved while this page stayed loaded, and the
    /// switch if Settings changed it. The dictionary entries and any half-typed edit are left alone.
    /// </summary>
    public void RefreshSuggestions(MuesliSettings current)
    {
        _loading = true;
        SuggestionsEnabled = current.EnableDictionaryCorrectionPrompts;
        _loading = false;
        var suggestions = current.DictionarySuggestions ?? [];
        if (suggestions.SequenceEqual(_allSuggestions)) return;
        _allSuggestions = suggestions;
        OnPropertyChanged(nameof(HasSuggestions));
        OnPropertyChanged(nameof(HasSuggestionPages));
        ApplySuggestionPage();
    }

    private void ApplySection() =>
        SectionItems = Items.Where(item => item.IsShortcut == ShowsShortcuts).ToList();

    private void ApplySuggestionPage()
    {
        var count = _allSuggestions.Count;
        var pages = Math.Max(1, (count + SuggestionPageSize - 1) / SuggestionPageSize);
        SuggestionPage = Math.Clamp(SuggestionPage, 0, pages - 1);
        var start = SuggestionPage * SuggestionPageSize;
        Suggestions = _allSuggestions.Skip(start).Take(SuggestionPageSize).ToList();
        SuggestionRangeText = count == 0 ? "" : $"{start + 1}-{Math.Min(start + SuggestionPageSize, count)} of {count}";
        HasPreviousPage = SuggestionPage > 0;
        HasNextPage = SuggestionPage + 1 < pages;
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
    }

    private bool CanDeleteEntry() => !string.IsNullOrWhiteSpace(EditingId);

    /// <summary>
    /// Refuses a save: the same text is shown inline beside the field and announced on the page's
    /// status bar, so the reason is visible whether or not the bar is on screen.
    /// </summary>
    private void Reject(string message)
    {
        ValidationMessage = message;
        StatusMessage = message;
        IsStatusOpen = true;
    }
}

public sealed record DictionaryListItem(
    string Id,
    string Phrase,
    string Replacement,
    double MatchingThreshold)
{
    public DictionaryEntryKind Kind { get; init; }
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string? ImportSource { get; init; }

    public bool IsShortcut => Kind == DictionaryEntryKind.Shortcut;
    public bool CanMoveToWords => IsShortcut && !string.IsNullOrWhiteSpace(Replacement);
    public bool HasAliases => Aliases.Count > 0;
    public bool IsImported => !string.IsNullOrWhiteSpace(ImportSource);
    public string ImportLabel => IsImported ? $"Imported from {ImportSource}" : "";
    public string InsertsLabel => !IsShortcut ? "" : Replacement.Length == 0 ? "Removes the spoken phrase" : $"Inserts  ·  {Replacement}";
    public string AliasesLabel => HasAliases
        ? $"{(IsShortcut ? "Also triggered by" : "Also heard as")}  ·  {string.Join(", ", Aliases)}"
        : "";

    public string ReplacementLabel => IsShortcut ? InsertsLabel : HasAliases ? AliasesLabel : "Recognize as spoken";
    public string ThresholdLabel => $"{MatchingThreshold:P0} match";

    public static DictionaryListItem From(DictionaryEntryRecord entry) => new(
        entry.Id,
        entry.IsShortcut ? entry.Phrase : entry.TargetWord,
        entry.IsShortcut ? entry.Replacement : "",
        entry.MatchingThreshold)
    {
        Kind = entry.Kind,
        Aliases = entry.Aliases,
        ImportSource = entry.ImportSource
    };
}

public sealed record DictionaryReviewItem(string Id, string Trigger, string Expansion)
{
    public string Display => $"{Trigger} → {Expansion}";
    public string AccessibleName => $"{Trigger} expands to {Expansion}";
}
