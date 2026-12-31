using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

/// <summary>One word or voice shortcut in the review list.</summary>
public sealed partial class SetupImportItemViewModel(SetupImportItem item, string automationId) : ObservableObject
{
    public SetupImportItem Item { get; } = item;
    public string AutomationId { get; } = automationId;
    [ObservableProperty] public partial bool IsSelected { get; set; }

    /// <summary>There is nothing to import for an entry muesli already has.</summary>
    public bool CanSelect => Item.Status is not (SetupImportStatus.AlreadyInMuesli or SetupImportStatus.SpokenConflict);
    public string Phrase => Item.Entry.Phrase;
    public string Detail => Item.Entry.Kind == DictionaryEntryKind.Shortcut
        ? $"→ {SetupImportPlan.OneLine(Item.Entry.Replacement)}"
        : Item.Entry.Aliases.Length > 0 ? $"Also heard as {string.Join(", ", Item.Entry.Aliases)}" : "";
    public bool HasDetail => Detail.Length > 0;
    /// <summary>The exact text a shortcut types, for the tooltip: the list shows one shortened line.</summary>
    public string FullText => Item.Entry.Kind == DictionaryEntryKind.Shortcut ? Item.Entry.Replacement : Phrase;
    public string Badge => Item.Badge;
    public bool HasConflict => Item.NeedsReview;
    public bool HasNote => Badge.Length > 0 && !HasConflict;
    public string AccessibleName => string.Join(". ", ((string[])[Phrase, Detail, Badge]).Where(text => text.Length > 0));
}

/// <summary>One source under "Bring your setup over": a detected app, or a file the user chose.</summary>
public sealed partial class SetupImportCardViewModel(SetupImportViewModel owner, SetupImportSource source, bool detected) : ObservableObject
{
    public SetupImportSource Source { get; } = source;
    public string Name => Source.IsSelectedWisprFile ? "Wispr Flow · Selected file" : Source.Name;
    public string? IconPath { get; } = source.IsSelectedWisprFile ? owner.WisprIconPath : source.IconPath;
    public string FallbackGlyph => detected ? "\uECAA" : "\uE8A5";
    /// <summary>The app id or file suffix for this card’s automation ids.</summary>
    public string Key { get; } = detected ? source.Id : "file";
    public bool CanRemove => !detected && !IsBusy;

    /// <summary>What the source holds, once the user asked to review it.</summary>
    internal IReadOnlyList<DictionaryEntryRecord>? Entries { get; set; }

    [NotifyPropertyChangedFor(nameof(HasItems), nameof(Shortcuts), nameof(Words), nameof(ShortcutsTitle), nameof(WordsTitle), nameof(HasShortcuts), nameof(HasWords))]
    [ObservableProperty] public partial IReadOnlyList<SetupImportItemViewModel> Items { get; internal set; } = [];
    [NotifyPropertyChangedFor(nameof(CanRemove), nameof(CanReview), nameof(CanImport), nameof(ReviewLabel))]
    [ObservableProperty] public partial bool IsBusy { get; internal set; }
    [NotifyPropertyChangedFor(nameof(CanReview), nameof(CanImport), nameof(ShowItems))]
    [ObservableProperty] public partial bool IsImported { get; internal set; }
    [NotifyPropertyChangedFor(nameof(ReviewLabel))]
    [ObservableProperty] public partial bool IsError { get; internal set; }
    [ObservableProperty] public partial string Status { get; internal set; } = source.Id switch
    {
        SetupImportSource.WillowVoice => "Direct import isn’t available.",
        SetupImportSource.WisprFlow when !source.HasDictionary => "No local dictionary found.",
        SetupImportSource.WisprFlow => "Words and voice shortcuts on this PC",
        _ => "Reading…"
    };

    public bool HasItems => Items.Count > 0;
    public bool ShowItems => HasItems && !IsImported;
    public bool CanReview => Source.HasDictionary && !HasItems && !IsBusy && !IsImported;
    public string ReviewLabel => IsError ? "Try again" : "Review";
    public IReadOnlyList<SetupImportItemViewModel> Shortcuts => [.. Items.Where(item => item.Item.Entry.Kind == DictionaryEntryKind.Shortcut)];
    public IReadOnlyList<SetupImportItemViewModel> Words => [.. Items.Where(item => item.Item.Entry.Kind == DictionaryEntryKind.Vocabulary)];
    public bool HasShortcuts => Shortcuts.Count > 0;
    public bool HasWords => Words.Count > 0;
    public string ShortcutsTitle => $"Voice shortcuts ({Shortcuts.Count:N0})";
    public string WordsTitle => $"Dictionary words ({Words.Count:N0})";
    public int SelectedCount => Items.Count(item => item.IsSelected);
    public bool CanImport => ShowItems && !IsBusy && SelectedCount > 0;
    public string ImportLabel => SelectedCount == 1 ? "Import 1 item" : $"Import {SelectedCount:N0} items";

    public string ReviewId => $"OnboardingImportReview_{Key}";
    public string ImportId => $"OnboardingImportRun_{Key}";
    public string SelectNewId => $"OnboardingImportSelectNew_{Key}";
    public string ClearId => $"OnboardingImportClear_{Key}";
    public string RemoveId => $"OnboardingImportRemove_{Key}";
    public string StatusId => $"OnboardingImportStatus_{Key}";
    public string ErrorId => $"OnboardingImportError_{Key}";

    [RelayCommand] private Task ReviewAsync() => owner.ReviewAsync(this);
    [RelayCommand] private Task ImportAsync() => owner.ImportAsync(this);
    [RelayCommand] private void Remove() => owner.Remove(this);

    /// <summary>Picks everything that changes nothing already in muesli; conflicts are picked one by one.</summary>
    [RelayCommand]
    private void SelectNew()
    {
        foreach (var item in Items) item.IsSelected = item.Item.SelectedByDefault;
    }

    [RelayCommand]
    private void Clear()
    {
        foreach (var item in Items) item.IsSelected = false;
    }

    internal void RefreshCounts()
    {
        OnPropertyChanged(nameof(ShowItems));
        OnPropertyChanged(nameof(CanReview));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(ImportLabel));
        if (!ShowItems || IsBusy || IsError) return;
        var conflicts = Items.Count(item => item.Item.NeedsReview);
        Status = $"{SelectedCount:N0} of {Items.Count:N0} selected" + (conflicts == 0 ? "" : conflicts == 1 ? " · 1 conflict to review" : $" · {conflicts:N0} conflicts to review");
    }
}

/// <summary>
/// macOS "Bring your setup over". Sources are only read when the user asks to review one, nothing is
/// added until they import what they picked, and leaving the step changes nothing.
/// </summary>
public sealed partial class SetupImportViewModel(
    Func<IReadOnlyList<DictionaryEntryRecord>> loadDictionary,
    Action<IReadOnlyList<DictionaryEntryRecord>> saveDictionary,
    IFilePickerService filePicker,
    IReadOnlyList<SetupImportSource> detected,
    Func<SetupImportSource, IReadOnlyList<DictionaryEntryRecord>>? read = null) : ObservableObject, IDisposable
{
    private readonly Func<SetupImportSource, IReadOnlyList<DictionaryEntryRecord>> _read = read ?? (source => source.Read());
    private bool _disposed;
    private bool _arranging;
    private bool _imported;

    [NotifyPropertyChangedFor(nameof(HasCards), nameof(WouldSkip))]
    [ObservableProperty] public partial IReadOnlyList<SetupImportCardViewModel> Cards { get; private set; } = [];

    /// <summary>A source is being read or imported, so setup stays on this step until it is done.</summary>
    [ObservableProperty] public partial bool IsBusy { get; private set; }

    /// <summary>Why a chosen file could not be opened at all.</summary>
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    [ObservableProperty] public partial string Message { get; private set; } = "";

    public bool HasMessage => Message.Length > 0;
    public bool HasCards => Cards.Count > 0;

    internal string? WisprIconPath => detected.FirstOrDefault(source => source.Id == SetupImportSource.WisprFlow)?.IconPath;

    // An installed app without a readable source appears in the manual import view,
    // but never adds an otherwise empty step to the user's first run.
    public bool HasDetected => detected.Any(source => source.HasDictionary);

    /// <summary>Continuing now imports nothing.</summary>
    public bool WouldSkip => HasCards && !_imported;

    /// <summary>Shows the detected sources. They are not read.</summary>
    public void Show()
    {
        if (!HasCards && detected.Count > 0)
            Cards = [.. detected.Select(source => new SetupImportCardViewModel(this, source, detected: true))];
    }

    [RelayCommand]
    private async Task ChooseFileAsync()
    {
        if (IsBusy) return;
        Message = "";
        SetupImportSource source;
        try
        {
            var picked = await filePicker.PickOpenFileAsync(new FilePickerRequest("Choose a dictionary", [".json", ".sqlite"]));
            if (picked is null || _disposed) return;
            source = SetupImportSource.FromFile(picked.Path);
        }
        catch (Exception)
        {
            Message = "Couldn’t open that file. Choose another dictionary and try again.";
            return;
        }

        // Choosing the same file again reads it again; another file takes its place.
        var card = Cards.FirstOrDefault(card => string.Equals(card.Source.Path, source.Path, StringComparison.OrdinalIgnoreCase) && !card.IsImported);
        if (card is null)
        {
            card = new SetupImportCardViewModel(this, source, detected: false);
            Cards = [.. Cards.Where(existing => existing.Key != card.Key), card];
        }
        await ReviewAsync(card);
    }

    internal async Task ReviewAsync(SetupImportCardViewModel card)
    {
        if (!card.Source.HasDictionary || !Begin(card, "Reading…")) return;
        try
        {
            card.Entries = await Task.Run(() => _read(card.Source));
            if (_disposed) return;
            card.IsError = false;
            Arrange();
            if (!card.HasItems) card.Status = "There are no dictionary words or voice shortcuts here.";
        }
        catch (Exception exception)
        {
            Fail(card, exception is SetupImportException ? exception.Message : $"Couldn't read the dictionary from {card.Name}. Check the file and try again.");
        }
        finally { End(card); }
    }

    internal async Task ImportAsync(SetupImportCardViewModel card)
    {
        if (!card.CanImport) return;
        // Only what the user saw and ticked; the source and muesli's dictionary may both have moved on.
        var picked = card.Items.Where(item => item.IsSelected).Select(item => item.Item.Reviewed).ToHashSet(StringComparer.Ordinal);
        if (!Begin(card, "Importing…")) return;
        try
        {
            var fresh = await Task.Run(() => _read(card.Source));
            if (_disposed) return;
            card.Entries = fresh;
            var existing = loadDictionary();
            var current = Review(existing).First(entry => entry.Card == card).Items.Where(item => picked.Contains(item.Reviewed)).ToList();
            if (current.Count != picked.Count)
            {
                card.IsError = false;
                Arrange();
                card.IsError = true;
                card.Status = "The dictionary changed since you reviewed it. Check the list, then import again.";
                return;
            }

            var result = SetupImportPlan.Merge(existing, current.Select(item => item.Entry));
            if (result.Added + result.Updated > 0) saveDictionary(result.Entries);
            card.IsError = false;
            card.IsImported = _imported = true;
            card.Status = result.Summary;
            OnPropertyChanged(nameof(WouldSkip));
            Arrange();
        }
        catch (Exception exception)
        {
            // The dictionary is saved in one transaction, so a failure leaves it as it was.
            Fail(card, exception is SetupImportException ? exception.Message : $"Nothing was imported. {exception.Message}");
        }
        finally { End(card); }
    }

    internal void Remove(SetupImportCardViewModel card)
    {
        if (IsBusy) return;
        Cards = [.. Cards.Where(existing => existing != card)];
        Arrange();
    }

    private bool Begin(SetupImportCardViewModel card, string status)
    {
        if (IsBusy || _disposed) return false;
        IsBusy = card.IsBusy = true;
        card.Status = status;
        return true;
    }

    private void End(SetupImportCardViewModel card)
    {
        IsBusy = card.IsBusy = false;
        card.RefreshCounts();
    }

    private static void Fail(SetupImportCardViewModel card, string message)
    {
        card.IsError = true;
        card.Status = message;
    }

    /// <summary>Every source under review against muesli's dictionary; the most recently used app comes first.</summary>
    private IEnumerable<(SetupImportCardViewModel Card, IReadOnlyList<SetupImportItem> Items)> Review(IReadOnlyList<DictionaryEntryRecord> existing)
    {
        var cards = Cards.Where(card => card is { Entries: not null, IsImported: false }).OrderByDescending(card => card.Source.ModifiedAt).ToList();
        return cards.Zip(SetupImportPlan.Review(existing, [.. cards.Select(card => (card.Name, card.Entries!))]));
    }

    /// <summary>Lists what each source offers now, keeping the user's ticks on items that did not change.</summary>
    private void Arrange()
    {
        foreach (var (card, items) in Review(loadDictionary()).ToList())
        {
            var before = card.Items.GroupBy(item => item.Item.Reviewed, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Any(item => item.IsSelected), StringComparer.Ordinal);
            card.Items = [.. items.Select((item, index) =>
            {
                var row = new SetupImportItemViewModel(item, $"OnboardingImportItem_{card.Key}_{index}")
                {
                    IsSelected = before.TryGetValue(item.Reviewed, out var selected) ? selected : item.SelectedByDefault
                };
                row.PropertyChanged += (_, _) => OnSelectionChanged(card, row);
                return row;
            })];
            card.RefreshCounts();
        }
    }

    /// <summary>Two entries for the same phrase are never both imported: the latest tick wins.</summary>
    private void OnSelectionChanged(SetupImportCardViewModel card, SetupImportItemViewModel row)
    {
        if (_arranging) return;
        if (row.IsSelected)
        {
            _arranging = true;
            try
            {
                foreach (var other in Cards.Where(other => !other.IsImported).SelectMany(other => other.Items))
                    if (other != row && other.IsSelected && SetupImportPlan.Overlaps(other.Item.Entry, row.Item.Entry)) other.IsSelected = false;
            }
            finally { _arranging = false; }
        }
        foreach (var other in Cards)
        {
            if (!IsBusy && other.ShowItems) other.IsError = false;
            other.RefreshCounts();
        }
    }

    /// <summary>Setup has closed: a read that is still running must not import afterwards.</summary>
    public void Dispose() => _disposed = true;
}
