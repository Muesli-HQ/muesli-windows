using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>
/// The Vocabulary page, which code, routes and files call the dictionary: one list of words and one of
/// voice shortcuts, as on macOS. What may be saved is decided by <see cref="DictionaryEntryDraft"/> in
/// Core; this type only lists, loads and saves.
/// </summary>
public partial class DictionaryPageViewModel(
    WinUiLibraryContext library,
    WinUiSettingsContext settings,
    IFilePickerService filePickers,
    IAppDialogService dialogs) : ObservableObject
{
    private const int PageSize = 25;
    private readonly DictionaryExchangeService _exchange = new();
    private IReadOnlyList<DictionaryListItem> _allItems = [];

    [ObservableProperty] public partial DictionaryEntryKind Section { get; private set; } = DictionaryEntryKind.Vocabulary;
    [ObservableProperty] public partial IReadOnlyList<DictionaryListItem> Items { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DictionarySuggestion> Suggestions { get; private set; } = [];
    [ObservableProperty] public partial bool SuggestionsEnabled { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";
    [ObservableProperty] public partial bool IsStatusOpen { get; set; }
    [ObservableProperty] public partial bool IsStatusError { get; private set; }
    [ObservableProperty] public partial int PageIndex { get; private set; }
    [ObservableProperty] public partial string PageLabel { get; private set; } = "Page 1 of 1";
    [ObservableProperty] public partial bool HasPreviousPage { get; private set; }
    [ObservableProperty] public partial bool HasNextPage { get; private set; }

    public bool IsWords => Section == DictionaryEntryKind.Vocabulary;
    public string AddLabel => IsWords ? "Add word" : "Add shortcut";
    public string SectionDescription => IsWords
        ? "Names, brands and terms Muesli should spell your way, in dictations, meetings and imported media."
        : "Say a phrase and Muesli inserts the text you saved. Shortcuts work in dictation only, never in meetings or imported media, and only when the whole phrase matches.";

    public bool HasItems => Items.Count > 0;
    /// <summary>Search only earns its place once a section spans more than one page.</summary>
    public bool IsSearchUseful => _allItems.Count(item => item.Entry.Kind == Section) > PageSize;
    /// <summary>
    /// Corrections the monitor noticed and the user has not yet answered. Shown even with the
    /// switch off, as on macOS, so earlier suggestions can still be added or dismissed.
    /// </summary>
    public bool HasSuggestions => Suggestions.Count > 0;

    public string EmptyStateTitle => !string.IsNullOrWhiteSpace(SearchText)
        ? IsWords ? "No words match your search" : "No shortcuts match your search"
        : IsWords ? "No words yet" : "No shortcuts yet";
    public string EmptyStateInstruction => !string.IsNullOrWhiteSpace(SearchText)
        ? "Try a different phrase or clear the search box."
        : IsWords
            ? "Add a preferred spelling and any common mishearings."
            : "Add a spoken phrase and the text it should insert.";

    public void Load() => Reload();

    public void ShowSection(DictionaryEntryKind section) => Section = section;

    partial void OnSectionChanged(DictionaryEntryKind value)
    {
        PageIndex = 0;
        // Clearing the search filters the new section; without one it still has to be filled.
        if (SearchText.Length > 0) SearchText = "";
        else ApplyFilter();
        OnPropertyChanged(nameof(IsWords));
        OnPropertyChanged(nameof(AddLabel));
        OnPropertyChanged(nameof(SectionDescription));
        NotifyEmptyState();
        CloseStatus();
    }

    partial void OnSearchTextChanged(string value)
    {
        PageIndex = 0;
        ApplyFilter();
        NotifyEmptyState();
    }

    partial void OnItemsChanged(IReadOnlyList<DictionaryListItem> value)
    {
        OnPropertyChanged(nameof(HasItems));
        NotifyEmptyState();
    }

    [RelayCommand]
    private void PreviousPage()
    {
        if (!HasPreviousPage) return;
        PageIndex--;
        ApplyFilter();
    }

    [RelayCommand]
    private void NextPage()
    {
        if (!HasNextPage) return;
        PageIndex++;
        ApplyFilter();
    }

    [RelayCommand]
    private void AcceptSuggestion(DictionarySuggestion? suggestion)
    {
        if (suggestion is null) return;
        // Same rules as the "Add correction?" card (macOS acceptDictionarySuggestion).
        var current = library.LoadDictionary();
        var shortcut = DictionaryEntryRules.FindShortcut(current, suggestion.Observed);
        var (updated, dictionary) = DictionarySuggestionLedger.Accept(settings.Load(), suggestion, current);
        if (dictionary is not null) library.SaveDictionary(dictionary);
        settings.Save(updated);
        Reload();
        if (shortcut is null) CloseStatus();
        else ShowStatus($"“{suggestion.Observed.Trim()}” is a voice shortcut, so no word was added.");
    }

    [RelayCommand]
    private void DismissSuggestion(DictionarySuggestion? suggestion)
    {
        if (suggestion is null) return;
        // Dismissing here is the card's Ignore: the correction is not offered again.
        settings.Save(DictionarySuggestionLedger.Ignore(settings.Load(), suggestion));
        Reload();
        CloseStatus();
    }

    /// <summary>Saves the editor's draft. Returns why it was refused, or null once it is stored.</summary>
    public string? Save(DictionaryEntryDraft draft, DictionaryEntryRecord? original)
    {
        try
        {
            var entries = library.LoadDictionary();
            var (updated, error) = draft.Save(entries, original);
            if (updated is null) return error;
            library.SaveDictionary(updated);
            Reload();
            // A new row must be visible, not on another page or hidden by the search.
            if (original is null) Reveal(updated[^1].Id);
            CloseStatus();
            return null;
        }
        catch (Exception exception)
        {
            return $"Could not save: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteEntryAsync(DictionaryListItem? item, CancellationToken cancellationToken)
    {
        if (item is null) return;
        var shortcut = item.Entry.Kind == DictionaryEntryKind.Shortcut;
        try
        {
            var choice = await dialogs.ConfirmAsync(
                shortcut
                    ? $"Saying “{item.Title}” will no longer insert its saved text."
                    : $"Muesli will no longer correct to “{item.Title}”.",
                shortcut ? "Delete shortcut?" : "Delete word?",
                "Delete",
                "Cancel",
                cancellationToken);
            if (choice != AppDialogChoice.Primary) return;
            library.SaveDictionary(library.LoadDictionary().Where(entry => entry.Id != item.Entry.Id).ToList());
            Reload();
            CloseStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not delete “{item.Title}”: {exception.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task MoveEntryAsync(DictionaryListItem? item, CancellationToken cancellationToken)
    {
        if (item is null) return;
        var toShortcuts = item.Entry.Kind == DictionaryEntryKind.Vocabulary;
        var phrase = item.Entry.Phrase.Trim();
        try
        {
            var choice = await dialogs.ConfirmAsync(
                toShortcuts
                    ? $"Saying “{phrase}” will insert “{item.Entry.Replacement.Trim()}” in dictation only, and only when the whole phrase matches. Meetings and imported media will no longer be corrected."
                    : $"“{phrase}” will be corrected to “{item.Entry.Replacement.Trim()}” in dictations, meetings and imported media, including close mishearings.",
                toShortcuts ? "Move to Shortcuts?" : "Move to Words?",
                "Move",
                "Cancel",
                cancellationToken);
            if (choice != AppDialogChoice.Primary) return;
            var (updated, error) = DictionaryEntryDraft.Move(library.LoadDictionary(), item.Entry.Id);
            if (updated is null)
            {
                ShowStatus(error!, isError: true);
                return;
            }
            library.SaveDictionary(updated);
            Reload();
            ShowStatus(toShortcuts ? $"“{phrase}” is now in Shortcuts." : $"“{phrase}” is now in Words.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not move “{phrase}”: {exception.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        try
        {
            var picked = await filePickers.PickSaveFileAsync(
                new FilePickerRequest("Export words and shortcuts", [".json"], "muesli-dictionary.json"),
                cancellationToken);
            if (picked is null) return;
            _exchange.Export(picked.Path, library.LoadDictionary());
            ShowStatus($"Words and shortcuts exported to {picked.DisplayName}.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not export the vocabulary: {exception.Message}", isError: true);
        }
    }

    [RelayCommand]
    private async Task ImportAsync(CancellationToken cancellationToken)
    {
        try
        {
            var picked = await filePickers.PickOpenFileAsync(
                new FilePickerRequest("Import words and shortcuts", [".json"]),
                cancellationToken);
            if (picked is null) return;
            var atReview = library.LoadDictionary().ToArray();
            var preview = _exchange.PreviewImport(picked.Path, atReview);
            if (!preview.IsValid)
            {
                ShowStatus(string.Join(" ", preview.Errors), isError: true);
                return;
            }

            if (preview.Additions.Count + preview.Conflicts.Count == 0)
            {
                ShowStatus(preview.Incoming.Count == 0
                    ? $"{picked.DisplayName} has no words or shortcuts."
                    : $"Everything in {picked.DisplayName} is already in your vocabulary.");
                return;
            }

            var message = new List<string>();
            if (preview.Additions.Count > 0) message.Add($"Add {Counted(preview.Additions)}.");
            if (preview.Conflicts.Count > 0)
                message.Add($"Update {Counted(preview.Conflicts.Select(conflict => conflict.Incoming).ToList())} you already have with the file’s version.");
            if (preview.Ambiguous.Count > 0)
            {
                var phrases = string.Join(", ", preview.Ambiguous.Take(3).Select(phrase => $"“{phrase}”")) +
                              (preview.Ambiguous.Count > 3 ? $" and {preview.Ambiguous.Count - 3:N0} more" : "");
                message.Add($"More than one entry will use {phrases}. In dictation, the shortcut is used.");
            }

            var choice = await dialogs.ConfirmAsync(string.Join(" ", message), "Import words and shortcuts?", "Import", "Cancel", cancellationToken);
            if (choice != AppDialogChoice.Primary) return;

            // Apply only the definitions the user reviewed. Do not reread a file that may have
            // been replaced, or let a suggestion accepted meanwhile become a silent overwrite.
            var updated = DictionaryExchangeService.MergeReviewed(atReview, library.LoadDictionary(), preview);
            if (updated is null)
            {
                ShowStatus("Your vocabulary changed. Review the import again.", isError: true);
                return;
            }
            library.SaveDictionary(updated);
            Reload();
            ShowStatus($"Imported {Counted(preview.Additions.Concat(preview.Conflicts.Select(conflict => conflict.Incoming)).ToList())}.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not import the vocabulary: {exception.Message}", isError: true);
        }
    }

    private static string Counted(IReadOnlyList<DictionaryEntryRecord> entries)
    {
        var shortcuts = entries.Count(entry => entry.Kind == DictionaryEntryKind.Shortcut);
        var words = entries.Count - shortcuts;
        var parts = new List<string>();
        if (words > 0) parts.Add(words == 1 ? "1 word" : $"{words:N0} words");
        if (shortcuts > 0) parts.Add(shortcuts == 1 ? "1 shortcut" : $"{shortcuts:N0} shortcuts");
        return parts.Count == 0 ? "0 entries" : string.Join(" and ", parts);
    }

    private void Reload()
    {
        ReloadEntries();
        // A settings file that carries an explicit "dictionarySuggestions": null defeats the
        // record initialiser on MuesliSettings.DictionarySuggestions (SettingsStore.cs:326), so
        // this used to throw ArgumentNullException out of Load() and take the whole shell down
        // with an unhandled exception the moment Dictionary was opened. Reproduced on a profile
        // whose settings file had that key nulled.
        var current = settings.Load();
        Suggestions = current.DictionarySuggestions?.Take(50).ToList() ?? [];
        _loadingSuggestionsEnabled = true;
        SuggestionsEnabled = current.EnableDictionaryCorrectionPrompts;
        _loadingSuggestionsEnabled = false;
        OnPropertyChanged(nameof(HasSuggestions));
    }

    private void ReloadEntries()
    {
        _allItems = library.LoadDictionary()
            .Select(entry => new DictionaryListItem(entry))
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        ApplyFilter();
    }

    private bool _loadingSuggestionsEnabled;

    /// <summary>
    /// Picks up suggestions the correction monitor saved while this page stayed loaded, a word its
    /// card added, and the switch if Settings changed it. An open editor keeps what was typed.
    /// </summary>
    public void RefreshSuggestions(MuesliSettings current)
    {
        var suggestions = current.DictionarySuggestions?.Take(50).ToList() ?? [];
        if (!suggestions.SequenceEqual(Suggestions))
        {
            Suggestions = suggestions;
            OnPropertyChanged(nameof(HasSuggestions));
            try
            {
                ReloadEntries();
            }
            catch (Exception exception)
            {
                // A bare dispatcher callback: a busy database must not end the app over a list refresh.
                ShowStatus($"Could not refresh the vocabulary: {exception.Message}", isError: true);
            }
        }

        if (SuggestionsEnabled != current.EnableDictionaryCorrectionPrompts)
        {
            _loadingSuggestionsEnabled = true;
            SuggestionsEnabled = current.EnableDictionaryCorrectionPrompts;
            _loadingSuggestionsEnabled = false;
        }
    }

    /// <summary>The macOS header switch: saved as soon as it changes.</summary>
    partial void OnSuggestionsEnabledChanged(bool value)
    {
        if (_loadingSuggestionsEnabled) return;
        var current = settings.Load();
        if (current.EnableDictionaryCorrectionPrompts == value) return;
        try
        {
            settings.Update(latest => latest with { EnableDictionaryCorrectionPrompts = value });
        }
        catch (Exception exception)
        {
            ShowStatus($"Could not save vocabulary suggestions: {exception.Message}", isError: true);
            _loadingSuggestionsEnabled = true;
            SuggestionsEnabled = current.EnableDictionaryCorrectionPrompts;
            _loadingSuggestionsEnabled = false;
        }
    }

    private IReadOnlyList<DictionaryListItem> Filtered()
    {
        var search = SearchText.Trim();
        return _allItems.Where(item => item.Entry.Kind == Section && item.Matches(search)).ToList();
    }

    private void Reveal(string id)
    {
        SearchText = "";
        var index = Filtered().ToList().FindIndex(item => item.Entry.Id == id);
        if (index < 0) return;
        PageIndex = index / PageSize;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var filtered = Filtered();
        var pageCount = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)PageSize));
        PageIndex = Math.Clamp(PageIndex, 0, pageCount - 1);
        Items = filtered.Skip(PageIndex * PageSize).Take(PageSize).ToList();
        PageLabel = $"Page {PageIndex + 1:N0} of {pageCount:N0} · {filtered.Count:N0} {(IsWords ? "words" : "shortcuts")}";
        HasPreviousPage = PageIndex > 0;
        HasNextPage = PageIndex + 1 < pageCount;
        OnPropertyChanged(nameof(IsSearchUseful));
    }

    private void NotifyEmptyState()
    {
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateInstruction));
    }

    /// <summary>The list shows an edit worked; only a message left from an earlier attempt has to go.</summary>
    private void CloseStatus() => IsStatusOpen = false;

    private void ShowStatus(string message, bool isError = false)
    {
        StatusMessage = message;
        IsStatusError = isError;
        IsStatusOpen = true;
    }
}

/// <summary>One row, worded as macOS words it.</summary>
public sealed record DictionaryListItem(DictionaryEntryRecord Entry)
{
    private readonly DictionaryEntryDraft _draft = DictionaryEntryDraft.From(Entry);

    private bool IsShortcut => Entry.Kind == DictionaryEntryKind.Shortcut;

    public string Title => _draft.Phrase.Trim();

    public string InsertsLabel => !IsShortcut ? ""
        : Entry.Replacement.Length == 0 ? "Removes the spoken phrase"
        : $"Inserts  ·  {Entry.Replacement}";
    public bool HasInserts => IsShortcut;

    public string AliasesLabel => _draft.Aliases.Count == 0 ? ""
        : $"{(IsShortcut ? "Also triggered by" : "Also heard as")}  ·  {string.Join(", ", _draft.Aliases.Select(alias => alias.Trim()))}";
    public bool HasAliases => _draft.Aliases.Count > 0;

    /// <summary>The threshold matching really uses; older and macOS rows can store one outside its range.</summary>
    public string ThresholdLabel => IsShortcut ? ""
        : $"{Math.Round(Math.Clamp(Entry.MatchingThreshold, DictionaryCorrectionService.MinimumThreshold, DictionaryCorrectionService.MaximumThreshold) * 100):0}% match";
    public bool HasThreshold => !IsShortcut;

    public string SourceLabel => $"Imported from {Entry.ImportSource}";
    public bool HasSource => !string.IsNullOrWhiteSpace(Entry.ImportSource);
    public bool IsOff => !Entry.IsEnabled;

    public bool CanMove => DictionaryEntryDraft.CanMove(Entry);
    public string EditName => $"Edit {Title}";
    public string DeleteName => $"Delete {Title}";
    public string MoveName => IsShortcut ? $"Move {Title} to Words" : $"Move {Title} to Shortcuts";
    public string MoveTip => IsShortcut ? "Move to Words" : "Move to Shortcuts";

    public string AutomationName => string.Join(", ", new[]
    {
        Title, IsOff ? "off" : "", InsertsLabel, AliasesLabel, ThresholdLabel, HasSource ? SourceLabel : ""
    }.Where(part => part.Length > 0)).Replace("  ·  ", ": ");

    public bool Matches(string search) => search.Length == 0 ||
        new[] { Entry.Phrase, Entry.Replacement }.Concat(Entry.Aliases)
            .Any(text => text.Contains(search, StringComparison.CurrentCultureIgnoreCase));
}
