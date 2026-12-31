using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.Tests;

/// <summary>What an import would change in muesli's dictionary, and what the user agrees to on the setup step.</summary>
public sealed class SetupImportTests
{
    private static DictionaryEntryRecord Word(string phrase, params string[] aliases) => new() { Id = $"source-{phrase}", Phrase = phrase, Replacement = "", Aliases = aliases };
    private static DictionaryEntryRecord Shortcut(string phrase, string text) => new() { Id = $"source-{phrase}", Phrase = phrase, Replacement = text, Kind = DictionaryEntryKind.Shortcut };

    // ---- Review and merge

    [Fact]
    public void New_entries_are_added_after_the_ones_muesli_has()
    {
        DictionaryEntryRecord[] existing = [Word("Muesli") with { Id = "mine" }];
        DictionaryEntryRecord[] incoming = [Word("kube", "cube"), Shortcut("my address", "1 Synthetic Way\n")];

        Assert.All(Review(existing, incoming), item => Assert.True(item is { Status: SetupImportStatus.New, SelectedByDefault: true }));
        var result = SetupImportPlan.Merge(existing, incoming);

        Assert.Equal((2, 0, "Added 2 entries"), (result.Added, result.Updated, result.Summary));
        Assert.Equal(existing[0], result.Entries[0]);
        Assert.Equal(["cube"], result.Entries[1].Aliases);
        Assert.Equal((DictionaryEntryKind.Shortcut, "1 Synthetic Way\n"), (result.Entries[2].Kind, result.Entries[2].Replacement));
        Assert.Distinct(result.Entries.Select(entry => entry.Id));
    }

    [Fact]
    public void What_muesli_already_has_is_marked_and_changes_nothing()
    {
        DictionaryEntryRecord[] existing = [Word("kube", "cube"), Shortcut("my address", "1 Synthetic Way")];
        DictionaryEntryRecord[] incoming = [Word("kube", "Cube"), Word("kube"), Shortcut("My  Address", "1 Synthetic Way")];

        Assert.All(Review(existing, incoming), item => Assert.Equal((SetupImportStatus.AlreadyInMuesli, false), (item.Status, item.SelectedByDefault)));
        var result = SetupImportPlan.Merge(existing, incoming);
        Assert.Equal((3, "Already up to date"), (result.Skipped, result.Summary));
        Assert.Equal(existing, result.Entries);
    }

    [Fact]
    public void A_correction_written_as_an_old_replacement_counts_as_already_there()
    {
        DictionaryEntryRecord[] existing = [Word("cube") with { Replacement = "kube" }];
        Assert.Equal(SetupImportStatus.AlreadyInMuesli, Assert.Single(Review(existing, [Word("kube", "cube")])).Status);
    }

    [Fact]
    public void New_spellings_join_the_word_muesli_has()
    {
        DictionaryEntryRecord[] existing = [Word("kube", "cube") with { Id = "mine", MatchingThreshold = 0.9 }];
        var result = SetupImportPlan.Merge(existing, [Word("kube", "cube", "coob")]);

        Assert.Equal("Updated 1 entry", result.Summary);
        var kept = Assert.Single(result.Entries);
        Assert.Equal(("mine", 0.9), (kept.Id, kept.MatchingThreshold));
        Assert.Equal(["cube", "coob"], kept.Aliases);
    }

    [Fact]
    public void A_shortcut_with_other_text_waits_for_a_choice_and_replaces_only_when_picked()
    {
        DictionaryEntryRecord[] existing = [Shortcut("sign off", "Best,\nSam") with { Id = "mine" }, Word("Muesli")];
        var item = Assert.Single(Review(existing, [Shortcut("Sign off", "Cheers")]));

        Assert.True(item is { Status: SetupImportStatus.ReplacesEntry, SelectedByDefault: false, NeedsReview: true });
        Assert.Equal("Replaces muesli entry (→ Best, Sam)", item.Badge);
        Assert.Equal(existing, SetupImportPlan.Merge(existing, []).Entries);

        var replaced = SetupImportPlan.Merge(existing, [item.Entry]).Entries;
        Assert.Equal(("mine", "Cheers"), (replaced[0].Id, replaced[0].Replacement));
        Assert.Equal(existing[1], replaced[1]);
    }

    [Fact]
    public void A_spelling_muesli_uses_for_another_word_stays_with_that_word()
    {
        DictionaryEntryRecord[] existing = [Word("Cuba", "cube")];
        var item = Assert.Single(Review(existing, [Word("kube", "cube", "coob")]));
        Assert.Equal(["coob"], item.Entry.Aliases);
    }

    [Fact]
    public void Two_sources_that_disagree_offer_the_first_one_only()
    {
        var review = SetupImportPlan.Review([],
        [
            ("Wispr Flow", [Shortcut("sign off", "Cheers"), Word("Muesli")]),
            ("words.json", [Shortcut("sign off", "Best"), Word("Muesli")])
        ]);

        Assert.All(review[0], item => Assert.Equal(SetupImportStatus.New, item.Status));
        Assert.Equal([SetupImportStatus.ConflictsWithSource, SetupImportStatus.Duplicate], review[1].Select(item => item.Status));
        Assert.All(review[1], item => Assert.False(item.SelectedByDefault));
        Assert.Equal("Conflicts with Wispr Flow", review[1][0].Badge);
    }

    [Fact]
    public void A_word_and_a_shortcut_are_distinct_but_cannot_both_default_to_the_same_trigger()
    {
        var items = Review([], [Word("Muesli"), Shortcut("muesli", "muesli.works")]);
        Assert.Equal(SetupImportStatus.New, items[0].Status);
        Assert.True(items[0].SelectedByDefault);
        Assert.Equal(SetupImportStatus.ConflictsWithSource, items[1].Status);
        Assert.False(items[1].SelectedByDefault);
    }

    // ---- The setup step

    private static readonly SetupImportSource Wispr = new(SetupImportSource.WisprFlow, "Wispr Flow", @"C:\synthetic\flow.sqlite", DateTimeOffset.UnixEpoch.AddDays(2));
    private readonly Dictionary<string, Func<IReadOnlyList<DictionaryEntryRecord>>> _sources = [];
    private readonly Picker _picker = new();
    private List<DictionaryEntryRecord> _dictionary = [Shortcut("sign off", "Best") with { Id = "mine" }];
    private int _saves;
    private int _reads;

    private SetupImportViewModel Step(params SetupImportSource[] detected)
    {
        var step = new SetupImportViewModel(
            () => _dictionary, entries => { _saves++; _dictionary = [.. entries]; }, _picker, detected,
            source => { _reads++; return _sources[source.Path](); });
        step.Show();
        return step;
    }

    [Fact]
    public async Task An_installed_app_without_a_dictionary_cannot_be_reviewed_or_imported()
    {
        var app = new SetupImportSource(SetupImportSource.WillowVoice, "Willow Voice", "", DateTimeOffset.MinValue);
        var step = Step(app);
        Assert.False(step.HasDetected);
        var card = Assert.Single(step.Cards);
        Assert.Equal("Willow Voice", card.Name);
        Assert.False(card.CanReview);
        Assert.False(card.CanImport);
        await card.ReviewCommand.ExecuteAsync(null);
        await card.ImportCommand.ExecuteAsync(null);
        Assert.Equal((0, 0), (_reads, _saves));
        Assert.True(Step(app, Wispr).HasDetected);
    }

    [Fact]
    public async Task Choosing_another_flow_dictionary_identifies_the_app_and_distinguishes_the_file()
    {
        var file = Path.GetFullPath("flow.sqlite");
        _picker.Path = file;
        _sources[file] = () => [Word("Muesli")];
        var step = Step(Wispr);
        await step.ChooseFileCommand.ExecuteAsync(null);
        Assert.Equal(["Wispr Flow", "Wispr Flow · Selected file"], step.Cards.Select(card => card.Name));
        Assert.Equal("file", step.Cards[1].Key);
        Assert.True(step.Cards[1].CanImport);
        Assert.Equal((1, 0), (_reads, _saves));
    }

    [Fact]
    public async Task Nothing_is_read_before_review_and_nothing_is_saved_before_import()
    {
        _sources[Wispr.Path] = () => [Word("Muesli"), Shortcut("sign off", "Cheers"), Shortcut("my address", "1 Synthetic Way")];
        var step = Step(Wispr);
        var card = Assert.Single(step.Cards);
        Assert.Equal(0, _reads);
        Assert.True(step is { HasDetected: true, WouldSkip: true });
        Assert.True(card is { CanReview: true, CanImport: false, ShowItems: false, CanRemove: false });

        await card.ReviewCommand.ExecuteAsync(null);
        Assert.Equal((0, 2, "2 of 3 selected · 1 conflict to review"), (_saves, card.SelectedCount, card.Status));
        Assert.Equal(("Voice shortcuts (2)", "Dictionary words (1)"), (card.ShortcutsTitle, card.WordsTitle));

        // Leaving without importing.
        step.Dispose();
        Assert.Equal(0, _saves);
    }

    [Fact]
    public async Task Only_ticked_entries_are_imported()
    {
        _sources[Wispr.Path] = () => [Word("Muesli"), Word("kube"), Shortcut("sign off", "Cheers")];
        var card = Assert.Single(Step(Wispr).Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        card.Items[1].IsSelected = false;
        Assert.Equal(("1 of 3 selected · 1 conflict to review", "Import 1 item"), (card.Status, card.ImportLabel));

        await card.ImportCommand.ExecuteAsync(null);

        Assert.Equal((1, "Added 1 entry", true, false), (_saves, card.Status, card.IsImported, card.ShowItems));
        Assert.Equal(["sign off", "Muesli"], _dictionary.Select(entry => entry.Phrase));
        Assert.Equal(("mine", "Best"), (_dictionary[0].Id, _dictionary[0].Replacement));
    }

    [Fact]
    public async Task Clearing_the_selection_leaves_nothing_to_import_and_select_new_skips_conflicts()
    {
        _sources[Wispr.Path] = () => [Word("Muesli"), Shortcut("sign off", "Cheers")];
        var card = Assert.Single(Step(Wispr).Cards);
        await card.ReviewCommand.ExecuteAsync(null);

        card.ClearCommand.Execute(null);
        Assert.False(card.CanImport);
        await card.ImportCommand.ExecuteAsync(null);
        Assert.Equal(0, _saves);

        card.SelectNewCommand.Execute(null);
        Assert.Equal([true, false], card.Items.Select(item => item.IsSelected));
    }

    [Fact]
    public async Task Entries_for_the_same_phrase_are_never_both_ticked()
    {
        var file = Path.GetFullPath("words.json");
        _sources[Wispr.Path] = () => [Shortcut("greeting", "Hello")];
        _sources[file] = () => [Shortcut("greeting", "Hi")];
        _picker.Path = file;
        var step = Step(Wispr);
        await step.Cards[0].ReviewCommand.ExecuteAsync(null);
        await step.ChooseFileCommand.ExecuteAsync(null);

        var (wispr, words) = (step.Cards[0].Items[0], step.Cards[1].Items[0]);
        Assert.Equal((true, false), (wispr.IsSelected, words.IsSelected));
        words.IsSelected = true;
        Assert.False(wispr.IsSelected);
        await step.Cards[1].ImportCommand.ExecuteAsync(null);

        // The other source is compared again with what has just been imported.
        Assert.Equal(SetupImportStatus.ReplacesEntry, step.Cards[0].Items[0].Item.Status);
        Assert.False(step.Cards[0].Items[0].IsSelected);
        Assert.False(step.WouldSkip);
    }

    [Fact]
    public async Task A_dictionary_that_changed_since_the_review_asks_again()
    {
        _sources[Wispr.Path] = () => [Shortcut("greeting", "Hello"), Word("Muesli")];
        var card = Assert.Single(Step(Wispr).Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        card.Items[1].IsSelected = false;
        _dictionary.Add(Shortcut("greeting", "My own"));

        await card.ImportCommand.ExecuteAsync(null);

        Assert.Equal((0, true, true), (_saves, card.IsError, card.ShowItems));
        Assert.StartsWith("The dictionary changed since you reviewed it.", card.Status);
        Assert.Equal((SetupImportStatus.ReplacesEntry, false), (card.Items[0].Item.Status, card.Items[0].IsSelected));
        // The entry that did not change keeps the user's choice.
        Assert.False(card.Items[1].IsSelected);

        card.Items[0].IsSelected = true;
        Assert.False(card.IsError);
        await card.ImportCommand.ExecuteAsync(null);
        Assert.Equal("Hello", _dictionary.Last().Replacement);
    }

    [Fact]
    public async Task A_source_that_changed_since_the_review_asks_again()
    {
        _sources[Wispr.Path] = () => [Shortcut("greeting", "Hello")];
        var card = Assert.Single(Step(Wispr).Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        _sources[Wispr.Path] = () => [Shortcut("greeting", "Something else")];

        await card.ImportCommand.ExecuteAsync(null);

        Assert.Equal((0, true), (_saves, card.IsError));
        Assert.Equal("Something else", card.Items[0].Item.Entry.Replacement);
    }

    [Fact]
    public async Task A_source_that_cannot_be_read_says_why_and_can_be_tried_again()
    {
        _sources[Wispr.Path] = () => throw new SetupImportException("Close Wispr Flow first.");
        var step = Step(Wispr);
        var card = Assert.Single(step.Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        Assert.Equal((true, "Close Wispr Flow first.", "Try again", false), (card.IsError, card.Status, card.ReviewLabel, step.IsBusy));

        _sources[Wispr.Path] = () => [Word("Muesli")];
        await card.ReviewCommand.ExecuteAsync(null);
        Assert.Equal((false, "1 of 1 selected"), (card.IsError, card.Status));
    }

    [Fact]
    public async Task A_dictionary_that_cannot_be_saved_reports_it_and_keeps_the_review()
    {
        _sources[Wispr.Path] = () => [Word("Muesli")];
        var step = new SetupImportViewModel(() => _dictionary, _ => throw new IOException("The disk is full."), _picker, [Wispr], source => _sources[source.Path]());
        step.Show();
        var card = Assert.Single(step.Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        await card.ImportCommand.ExecuteAsync(null);

        Assert.Equal((true, "Nothing was imported. The disk is full.", true, false), (card.IsError, card.Status, card.CanImport, card.IsImported));
        Assert.True(step.WouldSkip);
    }

    [Fact]
    public async Task An_empty_source_says_so()
    {
        _sources[Wispr.Path] = () => [];
        var card = Assert.Single(Step(Wispr).Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        Assert.Equal(("There are no dictionary words or voice shortcuts here.", false), (card.Status, card.CanImport));
    }

    [Fact]
    public async Task Closing_setup_while_a_source_is_read_imports_nothing()
    {
        using var reading = new ManualResetEventSlim();
        _sources[Wispr.Path] = () => [Word("Muesli")];
        var step = Step(Wispr);
        var card = Assert.Single(step.Cards);
        await card.ReviewCommand.ExecuteAsync(null);
        _sources[Wispr.Path] = () => { reading.Wait(TimeSpan.FromSeconds(10)); return [Word("Muesli")]; };

        var import = card.ImportCommand.ExecuteAsync(null);
        Assert.True(step.IsBusy);
        step.Dispose();
        reading.Set();
        await import;

        Assert.Equal((0, false), (_saves, card.IsImported));
    }

    [Fact]
    public async Task A_file_can_be_chosen_replaced_and_removed_without_a_detected_app()
    {
        var step = Step();
        Assert.True(step is { HasDetected: false, HasCards: false, WouldSkip: false });
        await step.ChooseFileCommand.ExecuteAsync(null);
        Assert.False(step.HasCards);

        var (first, second) = (Path.GetFullPath("first.json"), Path.GetFullPath("second.json"));
        _sources[first] = () => [Word("one")];
        _sources[second] = () => [Word("two")];
        _picker.Path = first;
        await step.ChooseFileCommand.ExecuteAsync(null);
        await step.ChooseFileCommand.ExecuteAsync(null);
        Assert.Equal((2, "first.json"), (_reads, Assert.Single(step.Cards).Name));
        _picker.Path = second;
        await step.ChooseFileCommand.ExecuteAsync(null);
        var card = Assert.Single(step.Cards);
        Assert.Equal(("second.json", "OnboardingImportReview_file", "OnboardingImportItem_file_0"), (card.Name, card.ReviewId, card.Items[0].AutomationId));

        card.RemoveCommand.Execute(null);
        Assert.Equal((false, 0), (step.HasCards, _saves));
    }

    [Fact]
    public async Task A_picker_that_fails_leaves_a_message_and_no_card()
    {
        _picker.Failure = new InvalidOperationException("synthetic");
        var step = Step();
        await step.ChooseFileCommand.ExecuteAsync(null);
        Assert.Equal((true, false), (step.HasMessage, step.HasCards));
    }

    private static IReadOnlyList<SetupImportItem> Review(IReadOnlyList<DictionaryEntryRecord> existing, IReadOnlyList<DictionaryEntryRecord> incoming) =>
        SetupImportPlan.Review(existing, [("Synthetic", incoming)])[0];

    private sealed class Picker : IFilePickerService
    {
        public string? Path { get; set; }
        public Exception? Failure { get; set; }

        public Task<PickedFile?> PickOpenFileAsync(FilePickerRequest request, CancellationToken cancellationToken = default) =>
            Failure is { } failure ? throw failure : Task.FromResult(Path is { } path ? new PickedFile(path, "synthetic") : null);

        public Task<IReadOnlyList<PickedFile>> PickOpenFilesAsync(FilePickerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PickedFile?> PickSaveFileAsync(FilePickerRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> PickFolderAsync(string title,CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
