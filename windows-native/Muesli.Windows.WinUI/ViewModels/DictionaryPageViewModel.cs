using System.Collections.ObjectModel;
using System.Globalization;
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
    private const string DialogTitle = "Vocabulary";
    private const string SaveFailed = "Couldn’t save your vocabulary.";
    private IReadOnlyList<DictionarySuggestion> _allSuggestions = [];
    private IReadOnlyList<DictionaryEntryRecord> _entries = [];
    private DictionaryEntryRecord? _original;
    private bool _loading;

    [ObservableProperty] public partial IReadOnlyList<DictionarySuggestion> Suggestions { get; private set; } = [];
    [ObservableProperty] public partial bool SuggestionsEnabled { get; set; }
    [ObservableProperty] public partial string Phrase { get; set; } = "";
    [ObservableProperty] public partial string Replacement { get; set; } = "";
    [ObservableProperty] public partial double MatchingThreshold { get; set; } = DictionaryEntryRecord.DefaultMatchingThreshold;
    [ObservableProperty] public partial DictionaryEntryKind EditingKind { get; private set; }
    [ObservableProperty] public partial bool IsAddingAlias { get; private set; }
    [ObservableProperty] public partial string PendingAlias { get; set; } = "";
    [ObservableProperty] public partial int SectionIndex { get; set; }
    [ObservableProperty] public partial bool HasSectionItems { get; private set; }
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

    public ObservableCollection<DictionaryAliasItem> EditingAliases { get; } = [];
    public ObservableCollection<object> SectionItems { get; } = [];

    public DictionaryEntryKind Section => SectionIndex == 1 ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary;
    public bool ShowsShortcuts => Section == DictionaryEntryKind.Shortcut;
    public bool ShowsWords => !ShowsShortcuts;
    public bool ShowsSuggestionList => HasSuggestions && ShowsWords;
    private bool _transferring;
    public string AddLabel => ShowsShortcuts ? "Add shortcut" : "Add word";
    public string EmptyTitle => ShowsShortcuts ? "No shortcuts yet" : "No words yet";
    public string EmptyMessage => ShowsShortcuts
        ? "Add a spoken phrase and the text it should insert."
        : "Add a preferred spelling and any common mishearings.";
    public bool HasReview => Review is not null && ShowsWords;
    public bool HasReviewCount => ReviewCountText.Length > 0;

    public bool IsEditingShortcut => EditingKind == DictionaryEntryKind.Shortcut;
    public bool IsEditingWord => !IsEditingShortcut;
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
    public bool IsDuplicateAlias => EditingAliases.Any(alias => alias.Text.Equals(PendingAlias.Trim(), StringComparison.OrdinalIgnoreCase));
    public bool CanConfirmAlias => PendingAlias.Trim().Length > 0 && !IsDuplicateAlias;
    public bool HasEditingAliases => EditingAliases.Count > 0;
    public bool CanSaveEntry => !IsAddingAlias && Phrase.Trim().Length > 0 &&
        (!IsEditingShortcut || Replacement.Length > 0 || _original is { Replacement: "" });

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
    public double ThresholdMinimumPercent => Percent(ThresholdMinimum);
    public double ThresholdMaximumPercent => Percent(ThresholdMaximum);
    public double ThresholdPercent
    {
        get => Percent(MatchingThreshold);
        set
        {
            if (double.IsNaN(value) || Percent(value / 100) == ThresholdPercent) return;
            MatchingThreshold = Math.Clamp(Percent(value / 100) / 100, ThresholdMinimum, ThresholdMaximum);
        }
    }
    public string ThresholdText => $"{ThresholdPercent:0}";
    public string ThresholdLabel => $"{ThresholdPercent:0}%";
    public string ThresholdHelp =>
        $"How close a spoken word must be to this spelling before muesli replaces it, from {ThresholdMinimum:P0} " +
        $"to {ThresholdMaximum:P0}. Mishearings you list are always replaced, and shortcuts must match exactly.";

    public void Load() => Reload();

    public void EditItem(DictionaryListItem item) => Edit(item.Entry, item.Entry.Kind);

    public void EditNew() => Edit(null, Section);

    public void CommitThreshold(string typed)
    {
        if (double.TryParse(typed.Replace("%", "").Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var percent))
        {
            ThresholdPercent = percent;
        }
        OnPropertyChanged(nameof(ThresholdText));
    }

    private static double Percent(double threshold) => Math.Round(threshold * 100);

    private void Edit(DictionaryEntryRecord? original, DictionaryEntryKind kind)
    {
        _original = original;
        EditingKind = kind;
        Phrase = original is null ? "" : original.IsShortcut ? original.Phrase : original.TargetWord;
        Replacement = original is { IsShortcut: true } ? original.Replacement : "";
        MatchingThreshold = original?.MatchingThreshold ?? DictionaryEntryRecord.DefaultMatchingThreshold;
        ValidationMessage = "";
        EditingAliases.Clear();
        foreach (var alias in original?.Aliases ?? []) EditingAliases.Add(new DictionaryAliasItem(alias));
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
            Announce($"Could not save vocabulary suggestions: {exception.Message}");
            _loading = true;
            SuggestionsEnabled = current.EnableDictionaryCorrectionPrompts;
            _loading = false;
        }
    }
    partial void OnMatchingThresholdChanged(double value)
    {
        OnPropertyChanged(nameof(ThresholdPercent));
        OnPropertyChanged(nameof(ThresholdText));
        OnPropertyChanged(nameof(ThresholdLabel));
    }
    partial void OnValidationMessageChanged(string value) => OnPropertyChanged(nameof(HasValidationMessage));
    partial void OnPhraseChanged(string value)
    {
        ValidationMessage = "";
        NotifySaveState();
    }
    partial void OnReplacementChanged(string value) => NotifySaveState();
    partial void OnIsAddingAliasChanged(bool value) => NotifySaveState();
    partial void OnPendingAliasChanged(string value) => NotifyAliases();

    private void NotifyAliases()
    {
        OnPropertyChanged(nameof(IsDuplicateAlias));
        OnPropertyChanged(nameof(CanConfirmAlias));
        OnPropertyChanged(nameof(HasEditingAliases));
    }
    partial void OnEditingKindChanged(DictionaryEntryKind value)
    {
        OnPropertyChanged(nameof(IsEditingShortcut));
        OnPropertyChanged(nameof(IsEditingWord));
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
        OnPropertyChanged(nameof(ShowsWords));
        OnPropertyChanged(nameof(ShowsSuggestionList));
        OnPropertyChanged(nameof(AddLabel));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(HasReview));
        ApplySection();
    }
    partial void OnReviewChanged(DictionaryReviewItem? value) => OnPropertyChanged(nameof(HasReview));
    partial void OnReviewCountTextChanged(string value) => OnPropertyChanged(nameof(HasReviewCount));

    [RelayCommand]
    private void AddAlias() => IsAddingAlias = true;

    [RelayCommand]
    private void ConfirmAlias()
    {
        if (!CanConfirmAlias) return;
        EditingAliases.Add(new DictionaryAliasItem(PendingAlias.Trim()));
        DiscardAlias();
    }

    [RelayCommand]
    private void DiscardAlias()
    {
        PendingAlias = "";
        IsAddingAlias = false;
        NotifyAliases();
    }

    [RelayCommand]
    private void RemoveAlias(DictionaryAliasItem? alias)
    {
        if (alias is null) return;
        EditingAliases.Remove(alias);
        NotifyAliases();
    }

    public event Action<int>? RowRemoved;

    [RelayCommand]
    private void MoveToWords(DictionaryListItem? item) => RemoveRow(item, DictionaryBook.MoveToWords);

    [RelayCommand]
    private void DeleteItem(DictionaryListItem? item) => RemoveRow(item, DictionaryBook.Remove);

    private void RemoveRow(
        DictionaryListItem? item,
        Func<IReadOnlyList<DictionaryEntryRecord>, string, IReadOnlyList<DictionaryEntryRecord>> remove)
    {
        if (item is null) return;
        var index = SectionItems.IndexOf(item);
        Change(entries => remove(entries, item.Id), SaveFailed);
        if (SectionItems.OfType<DictionaryListItem>().All(row => row.Id != item.Id)) RowRemoved?.Invoke(index);
    }

    [RelayCommand]
    private void AddReviewToShortcuts() => ResolveReview(addShortcut: true);

    [RelayCommand]
    private void AddReviewToWords() => ResolveReview(addShortcut: false);

    private void ResolveReview(bool addShortcut)
    {
        if (Review is not { } review) return;
        Change(
            entries => DictionaryBook.ResolveReview(entries, review.Id, addShortcut),
            "Couldn’t save your shortcut decision. Please try again.");
    }

    private void Change(Func<IReadOnlyList<DictionaryEntryRecord>, IReadOnlyList<DictionaryEntryRecord>> change, string failure) =>
        Attempt(() => library.SaveDictionary(change(library.LoadDictionary())), failure);

    private void Attempt(Action save, string failure)
    {
        try
        {
            save();
            IsStatusOpen = false;
        }
        catch (Exception exception)
        {
            Announce($"{failure} {exception.Message}");
        }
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
        Attempt(() =>
        {
            var (updated, dictionary) = DictionarySuggestionLedger.Accept(settings.Load(), suggestion, library.LoadDictionary());
            if (dictionary is not null) library.SaveDictionary(dictionary);
            settings.Save(updated);
        }, SaveFailed);
    }

    [RelayCommand]
    private void DismissSuggestion(DictionarySuggestion? suggestion)
    {
        if (suggestion is null) return;
        // Dismissing here is the card's Ignore: the correction is not offered again.
        Attempt(() => settings.Save(DictionarySuggestionLedger.Ignore(settings.Load(), suggestion)), SaveFailed);
    }

    public bool SaveEntry()
    {
        if (!CanSaveEntry) return false;
        var draft = DictionaryBook.Draft(_original, EditingKind, Phrase, Replacement, MatchingThreshold, EditingAliases.Select(alias => alias.Text));
        try
        {
            var result = DictionaryBook.Save(library.LoadDictionary(), draft, _original);
            if (result.Saved is null)
            {
                ValidationMessage = result.Error ?? DictionaryBook.ChangedElsewhere;
                return false;
            }
            library.SaveDictionary(result.Entries);
        }
        catch (Exception exception)
        {
            ValidationMessage = $"{SaveFailed} {exception.Message}";
            return false;
        }

        IsStatusOpen = false;
        Reload();
        return true;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ExportAsync()
    {
        if (_transferring) return;
        _transferring = true;
        string message;
        try
        {
            var picked = await filePickers.PickSaveFileAsync(
                new FilePickerRequest("Export vocabulary and shortcuts", [".json"], "muesli-dictionary.json"),
                CancellationToken.None);
            if (picked is null) return;
            IsExporting = true;
            var entries = _entries;
            await Task.Run(() => DictionaryExchangeService.Export(picked.Path, entries));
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
            _transferring = false;
        }
        await dialogs.ShowInfoAsync(message, DialogTitle, CancellationToken.None);
    }

    /// <summary>macOS merges the file straight in (new words added, matching words updated) and reports the counts.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ImportAsync()
    {
        if (_transferring) return;
        _transferring = true;
        string message;
        try
        {
            var picked = await filePickers.PickOpenFileAsync(
                new FilePickerRequest("Import vocabulary and shortcuts", [".json"]),
                CancellationToken.None);
            if (picked is null) return;
            IsImporting = true;
            var imported = await Task.Run(() => DictionaryExchangeService.Read(picked.Path));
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
            _transferring = false;
        }
        await dialogs.ShowInfoAsync(message, DialogTitle, CancellationToken.None);
    }

    /// <summary>Re-reads entries and suggestions, for example after a prompt added one elsewhere.</summary>
    public void Reload()
    {
        // macOS lists every word, in the order they were added.
        var stored = library.LoadDictionary();
        _entries = DictionaryExchangeService.GroupSpellingPairs(stored);
        ApplySection();
        var reviews = DictionaryBook.Reviews(stored);
        Review = reviews.Count == 0 ? null : new DictionaryReviewItem(reviews[0].Id, reviews[0].Phrase.Trim(), reviews[0].Replacement);
        ReviewCountText = reviews.Count > 1 ? $"{reviews.Count} to review" : "";
        RefreshSuggestions(settings.Load());
    }

    /// <summary>
    /// Picks up suggestions the correction monitor saved while this page stayed loaded, and the
    /// switch if Settings changed it.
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
        OnPropertyChanged(nameof(ShowsSuggestionList));
        OnPropertyChanged(nameof(HasSuggestionPages));
        ApplySuggestionPage();
    }

    private void ApplySection()
    {
        var entries = _entries.Where(entry => entry.Kind == Section).ToList();
        MeetingBrowser.Sync(SectionItems, entries
            .Select((entry, index) => new DictionaryListItem(entry, index == 0, index == entries.Count - 1))
            .ToList());
        HasSectionItems = entries.Count > 0;
    }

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

    private void Announce(string message)
    {
        StatusMessage = message;
        IsStatusOpen = true;
    }
}

public sealed record DictionaryListItem(DictionaryEntryRecord Entry, bool IsFirst, bool IsLast)
{
    public string Id => Entry.Id;
    public string Phrase => IsShortcut ? Entry.Phrase : Entry.TargetWord;
    public bool IsShortcut => Entry.IsShortcut;
    public bool IsOff => !Entry.IsEnabled;
    public bool CanMoveToWords => IsShortcut && !string.IsNullOrWhiteSpace(Entry.Replacement);
    public bool HasAliases => Entry.Aliases.Count > 0;
    public bool IsImported => !string.IsNullOrWhiteSpace(Entry.ImportSource);
    public string ImportLabel => IsImported ? $"Imported from {Entry.ImportSource}" : "";
    public string InsertsLabel => !IsShortcut ? "" : Entry.Replacement.Length == 0 ? "Removes the spoken phrase" : $"Inserts  ·  {Entry.Replacement}";
    public string AliasesLabel => HasAliases
        ? $"{(IsShortcut ? "Also triggered by" : "Also heard as")}  ·  {string.Join(", ", Entry.Aliases)}"
        : "";
    public string DeleteLabel => $"Delete {Phrase}";
    public string MoveLabel => $"Move {Phrase} to Words";
    public string EditLabel => $"Edit {Phrase}";

    public string ReplacementLabel => IsShortcut ? InsertsLabel : HasAliases ? AliasesLabel : "Recognize as spoken";
    public string ThresholdLabel => $"{Entry.MatchingThreshold:P0} match";
}

public sealed record DictionaryAliasItem(string Text)
{
    public string RemoveLabel => $"Remove {Text}";

    public override string ToString() => Text;
}

public sealed record DictionaryReviewItem(string Id, string Trigger, string Expansion)
{
    public string Display => $"{Trigger} → {Expansion}";
    public string AccessibleName => $"{Trigger} expands to {Expansion}";
}
