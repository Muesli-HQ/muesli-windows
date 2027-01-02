using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.ViewModels
{
    /// <summary>The acceleration and cleanup half of the page needs packaged WinUI, so it is empty here.</summary>
    public partial class ModelsPageViewModel
    {
        private static bool IsProviderBusy => false;
        private static IReadOnlyList<ModelVariantItem> CleanupItems => [];
        private void RefreshAcceleration() { }
        private void ReloadCleanup() { }
    }
}

namespace Muesli.Windows.Tests
{
    /// <summary>The Models page against real settings files. Only the downloads are simulated.</summary>
    [Collection(TimingSensitiveCollection.Name)]
    public sealed class ModelsPageViewModelTests : IDisposable
    {
        private const string Pack = TranscriptionModelCatalog.TinyAsrRussianUkrainianModelId;
        private readonly TestDirectory _directory = new();
        private readonly Downloads _downloads = new();
        private App _app;

        public ModelsPageViewModelTests() => _app = new App(_directory.Path, _downloads);

        public void Dispose()
        {
            _app.Dispose();
            _directory.Dispose();
            TranscriptionLanguageSelection.Reset();
        }

        private ModelFamilyCardItem Card => _app.Page.Items.Single(card => card.Key == "tinyasr");
        private ModelVariantItem Shown => Card.SelectedVariant!;
        private MuesliSettings Saved => _app.Settings.Load();

        private void Restart()
        {
            _app.Dispose();
            TranscriptionLanguageSelection.Reset();
            _app = new App(_directory.Path, _downloads);
        }

        /// <summary>What the picker does when the user takes an item.</summary>
        private void Choose(string label) => Card.SelectedLanguage = Card.Languages.Single(language => language.Label == label);

        private void Use(string modelId, bool forMeetings = false) => _app.Models.SetActive(modelId, forMeetings);

        [Fact]
        public void ThereIsOneTinyAsrCardWithOnePickerForAllLanguages()
        {
            var labels = Card.Languages.Select(language => language.Label).ToList();

            Assert.Equal(
                [
                    "English", "Chinese (Simplified)", "Chinese (Traditional)", "French", "German", "Italian", "Japanese", "Kazakh", "Korean",
                    "Kyrgyz", "Lao", "Latvian", "Lithuanian", "Portuguese", "Russian", "Spanish", "Thai", "Ukrainian"
                ],
                labels);
            Assert.Equal(("English", "tinyasr-en"), (Card.SelectedLanguage!.Label, Shown.Id));
            Assert.True(Card.HasLanguagePicker);
            Assert.False(Card.HasVariantPicker);
            Assert.All(Card.Variants, variant => Assert.False(variant.IsLanguageSelectable));
            Assert.Equal("telegram-logo", Card.LogoFile);

            var copy = string.Join(' ', Card.Variants.Select(variant => $"{variant.DisplayName} {variant.Summary} {variant.SizeCaption}").Append(Card.FamilySummary));
            Assert.DoesNotMatch("(?i)int8|quantiz|bit|variant|\\bpack\\b", copy);
        }

        [Fact]
        public void TheOtherCardsKeepTheirPickers()
        {
            var others = _app.Page.Items.Where(card => card.Key != "tinyasr").ToList();

            Assert.All(others, card => Assert.False(card.HasLanguagePicker));
            Assert.All(others, card => Assert.Empty(card.Languages));
            Assert.All(others, card => Assert.Null(card.SelectedLanguage));
            Assert.Equal(["cohere-transcribe", "parakeet", "whisper"], others.Where(card => card.HasVariantPicker).Select(card => card.Key).Order());

            var whisper = others.Single(card => card.Key == "whisper");
            whisper.SelectedVariant = whisper.Variants.Single(variant => variant.Id == "whisper-tiny-multilingual");
            Assert.True(whisper.SelectedVariant.IsLanguageSelectable);
            _app.Page.SetLanguage(whisper.SelectedVariant, "fr");
            Assert.Equal("fr", Saved.ModelLanguages["whisper-tiny-multilingual"]);
            Assert.Equal(TranscriptionModelCatalog.TinyAsrDefaultModelId, Saved.TinyAsrModelId);
        }

        [Fact]
        public void LookingAtALanguageDownloadsAndActivatesNothing()
        {
            var before = Saved;

            Choose("Japanese");

            Assert.Equal("tinyasr-ja", Shown.Id);
            Assert.True(Shown.CanPrepare);
            Assert.False(Shown.CanSetActive);
            Assert.Empty(_downloads.Prepared);
            Assert.Equal((before.DictationModelId, before.FinalMeetingModelId), (Saved.DictationModelId, Saved.FinalMeetingModelId));
        }

        [Fact]
        public async Task ALanguageIsDownloadedThenActivatedAndDeletedOnItsOwn()
        {
            Choose("Chinese (Traditional)");
            await _app.Page.PrepareCommand.ExecuteAsync(Shown);

            Assert.Equal(["tinyasr-zh-hant"], _downloads.Prepared);
            Assert.True(Shown.ShowDownloadedChip);
            Assert.True(Shown.CanSetActive);

            _app.Page.SetActiveCommand.Execute(Shown);
            Assert.Equal("tinyasr-zh-hant", Saved.DictationModelId);
            Assert.True(Shown.ShowActiveChip);
            Assert.False(Shown.CanDelete);
            Assert.Equal("TinyASR. Chinese (Traditional). Active.", Card.AccessibleName);

            // The other script is a separate download.
            Choose("Chinese (Simplified)");
            Assert.True(Shown.CanPrepare);

            Use(TranscriptionModelCatalog.RecommendedModelId);
            Choose("Chinese (Traditional)");
            await _app.Page.DeleteCommand.ExecuteAsync(Shown);
            Assert.True(Shown.CanPrepare);
            Assert.Equal("Chinese (Traditional)", Card.SelectedLanguage!.Label);
        }

        [Fact]
        public async Task NanoFilesThisSessionCannotUseAreShownAndDeletedOnlyAfterNamingBothCopies()
        {
            const string nano = TranscriptionModelCatalog.RecommendedModelId;
            _downloads.Unusable[nano] = 2048;
            Use(nano);
            Use("parakeet-v3", forMeetings: true);
            var item = _app.Page.Items.SelectMany(card => card.Variants).Single(variant => variant.Id == nano);
            Assert.False(item.CanDelete);
            await _app.Page.DeleteCommand.ExecuteAsync(item);
            Assert.Null(_app.Dialogs.Confirmed);

            Use("parakeet-v3");
            Assert.Equal((true, true, false), (item.CanDelete, item.CanPrepare, item.CanSetActive));
            Assert.Contains("2 KB on disk", item.SizeCaption);
            Assert.Contains("2 KB", item.StateNote);

            await _app.Page.DeleteCommand.ExecuteAsync(item);

            Assert.Contains("ONNX and GGUF files and any unfinished downloads", _app.Dialogs.Confirmed);
            Assert.Contains("Other Muesli installs using this account may share them", _app.Dialogs.Confirmed);
            Assert.Equal((false, false), (item.CanDelete, item.HasStateNote));

            _downloads.Installed.Add("tinyasr-en");
            _app.Page.RefreshCommand.Execute(null);
            await _app.Page.DeleteCommand.ExecuteAsync(Shown);
            Assert.DoesNotContain("GGUF", _app.Dialogs.Confirmed);
        }

        [Fact]
        public void AnotherDownloadedLanguageTakesOverWhereTinyAsrIsInUse()
        {
            _downloads.Installed.UnionWith(["tinyasr-en", "tinyasr-de"]);
            Use("tinyasr-en");

            Choose("German");
            Assert.Equal("tinyasr-de", Saved.DictationModelId);
            Assert.NotEqual("tinyasr-de", Saved.FinalMeetingModelId);
            Assert.True(Shown.IsActive);

            // Without its download a language cannot take over, so dictation keeps working.
            Choose("French");
            Assert.Equal("tinyasr-de", Saved.DictationModelId);
            Assert.Equal(("tinyasr-fr", true), (Shown.Id, Shown.CanPrepare));
        }

        [Fact]
        public void ADownloadedLanguageDoesNotReplaceAnotherModel()
        {
            _downloads.Installed.UnionWith([TranscriptionModelCatalog.RecommendedModelId, "tinyasr-ko"]);
            Use(TranscriptionModelCatalog.RecommendedModelId);

            Choose("Korean");

            Assert.Equal(TranscriptionModelCatalog.RecommendedModelId, Saved.DictationModelId);
            Assert.True(Shown.CanSetActive);
        }

        [Fact]
        public async Task RussianAndUkrainianShareOneDownload()
        {
            Choose("Ukrainian");
            await _app.Page.PrepareCommand.ExecuteAsync(Shown);
            _app.Page.SetActiveCommand.Execute(Shown);
            var ukrainian = Shown;
            Assert.Equal((Pack, "uk"), (Saved.DictationModelId, Saved.ModelLanguages[Pack]));

            Choose("Russian");

            Assert.Same(ukrainian, Shown);
            Assert.True(Shown.IsActive);
            Assert.Equal([Pack], _downloads.Prepared);
            Assert.Equal((Pack, "ru"), (Saved.DictationModelId, Saved.ModelLanguages[Pack]));
            Assert.Equal("ru", TranscriptionLanguageSelection.Resolve(TranscriptionModelCatalog.GetRequired(Pack)));
        }

        [Fact]
        public void MeetingsAndDictationEachShowTheirOwnLanguage()
        {
            _downloads.Installed.UnionWith(["tinyasr-en", "tinyasr-ja", "tinyasr-es"]);
            Use("tinyasr-en");
            Use("tinyasr-ja", forMeetings: true);

            _app.Page.CategoryIndex = 1;
            Assert.Equal("Japanese", Card.SelectedLanguage!.Label);
            Choose("Spanish");
            Assert.Equal(("tinyasr-en", "tinyasr-es"), (Saved.DictationModelId, Saved.FinalMeetingModelId));

            _app.Page.CategoryIndex = 0;
            Assert.Equal("English", Card.SelectedLanguage!.Label);
        }

        [Fact]
        public void TheLanguageInUseIsShownAfterARestart()
        {
            _downloads.Installed.UnionWith(["tinyasr-en", Pack]);
            Use("tinyasr-en");
            Choose("Ukrainian");

            Restart();

            Assert.Equal((Pack, "uk"), (Saved.DictationModelId, Saved.ModelLanguages[Pack]));
            Assert.Equal("Ukrainian", Card.SelectedLanguage!.Label);
            Assert.True(Shown.IsActive);
            Assert.Equal("uk", TranscriptionLanguageSelection.Resolve(TranscriptionModelCatalog.GetRequired(Pack)));
        }

        [Fact]
        public void ALanguageThatIsNotInUseIsStillShownAfterARestart()
        {
            var dictation = Saved.DictationModelId;
            Choose("Kazakh");
            Restart();
            Assert.Equal("Kazakh", Card.SelectedLanguage!.Label);
            Assert.True(Shown.CanPrepare);

            Choose("Ukrainian");
            Restart();
            Assert.Equal("Ukrainian", Card.SelectedLanguage!.Label);
            Assert.Equal(dictation, Saved.DictationModelId);
            Assert.Empty(_downloads.Prepared);
        }

        [Fact]
        public void ProgressAndAnEmptiedPickerNeverChangeTheLanguage()
        {
            Choose("Thai");
            var (languages, saved) = (Card.Languages, Saved);

            // WinUI clears a picker's selection while it builds or removes it.
            Card.SelectedLanguage = null;
            for (var tick = 0; tick < 3; tick++) _app.Page.RefreshCommand.Execute(null);

            Assert.Equal("Thai", Card.SelectedLanguage!.Label);
            Assert.Same(languages, Card.Languages);
            Assert.Same(saved, Saved);
        }

        [Fact]
        public void AChangeMadeInChatShowsOnTheCard()
        {
            _downloads.Installed.Add(Pack);
            Choose("Russian");

            _app.Settings.Update(settings => settings with { ModelLanguages = new Dictionary<string, string> { [Pack] = "uk" } });

            Assert.Equal("Ukrainian", Card.SelectedLanguage!.Label);
        }

        private string[] Search(string text)
        {
            _app.Page.SearchText = text;
            return [.. _app.Page.Items.Select(card => card.Key)];
        }

        [Fact]
        public void SearchNamesTheMatchingChoiceWithoutSwitchingThePicker()
        {
            Choose("Thai");
            var initial = Card.FamilySummary;
            var saved = Saved;
            Search("uk");
            Assert.Contains("Ukrainian", Card.FamilySummary);
            Assert.Contains("Parakeet v3", _app.Page.Items.Single(card => card.Key == "parakeet").FamilySummary);
            Assert.Equal("Thai", Card.SelectedLanguage!.Label);
            Search("tinyasr");
            Assert.Equal(initial, Card.FamilySummary);
            Search("Ukrainian");
            Search("");
            Assert.Equal(initial, Card.FamilySummary);
            Assert.Same(saved, Saved);
        }

        [Theory]
        [InlineData("Russian")]
        [InlineData("ukrainian")]
        [InlineData("RU")]
        [InlineData("uk")]
        [InlineData("Russian Ukrainian")]
        public void RussianAndUkrainianFindTheOneTinyAsrCard(string query)
        {
            Assert.Single(Search(query), "tinyasr");
            Assert.False(_app.Page.HasNoSearchResults);
        }

        [Theory]
        [InlineData("tiny asr", "tinyasr")]
        [InlineData("TINYASR", "tinyasr")]
        [InlineData("wHiSpEr", "whisper")]
        [InlineData("parakeet unified", "parakeet")]
        [InlineData("cohere nano", "cohere-transcribe")]
        [InlineData("Qwén3", "qwen3-asr")]
        [InlineData("Kyrgyz", "tinyasr")]
        [InlineData("yue", "sensevoice")]
        public void AFamilyAModelOrALanguageFindsItsCard(string query, string card) => Assert.Contains(card, Search(query));

        [Theory]
        [InlineData("Ukrainian", "parakeet tinyasr")]
        [InlineData("uk", "parakeet tinyasr")]
        [InlineData("Russian", "parakeet qwen3-asr tinyasr whisper")]
        [InlineData("Hindi", "qwen3-asr whisper")]
        [InlineData("hi", "qwen3-asr whisper")]
        [InlineData("fa", "qwen3-asr")]
        [InlineData("tr", "qwen3-asr")]
        [InlineData("Maltese", "parakeet")]
        public void ALanguageShowsTheCardsThatHaveItAndLeavesEachAsItWas(string query, string cards)
        {
            Choose("Thai");
            var saved = Saved;
            var before = _app.Page.Items.Select(card => (card.Key, card.SelectedVariant, card.SelectedLanguage, Code: card.SelectedVariant!.SelectedLanguageCode)).ToList();

            Assert.Equal(cards.Split(' '), Search(query).Order());
            // Parakeet v3 has the language; the card still shows the variant it did, with no language to pick.
            Assert.Equal(before.Where(card => cards.Split(' ').Contains(card.Key)),
                _app.Page.Items.Select(card => (card.Key, card.SelectedVariant, card.SelectedLanguage, Code: card.SelectedVariant!.SelectedLanguageCode)));
            Search("");

            Assert.Equal(before, _app.Page.Items.Select(card => (card.Key, card.SelectedVariant, card.SelectedLanguage, Code: card.SelectedVariant!.SelectedLanguageCode)));
            foreach (var id in new[] { "parakeet-v3", "qwen3-asr-0.6b-int8" })
                Assert.False(_app.Page.Items.SelectMany(card => card.Variants).Single(variant => variant.Id == id).IsLanguageSelectable);
            Assert.Same(saved, Saved);
            Assert.Empty(_downloads.Prepared);
        }

        [Fact]
        public void SearchingChangesNoModelLanguageOrDownload()
        {
            _downloads.Installed.UnionWith(["tinyasr-en", Pack]);
            Use("tinyasr-en");
            Choose("Thai");
            var whisper = _app.Page.Items.Single(card => card.Key == "whisper");
            whisper.SelectedVariant = whisper.Variants[^1];
            var (saved, thai, variant, cards) = (Saved, Shown, whisper.SelectedVariant, _app.Page.Items);

            foreach (var query in new[] { "Russian", "German", "whisper", "zzz", "" })
            {
                Search(query);
                // A picker clears its selection when its card leaves the list.
                if (!_app.Page.Items.Contains(whisper)) whisper.SelectedVariant = null;
            }

            Assert.Equal(cards, _app.Page.Items);
            Assert.Same(saved, Saved);
            Assert.Same(thai, Shown);
            Assert.Equal("Thai", Card.SelectedLanguage!.Label);
            Assert.Same(variant, whisper.SelectedVariant);
            Assert.Empty(_downloads.Prepared);
        }

        [Fact]
        public async Task ResultsStayThroughRefreshesDownloadsAndSettingsChanges()
        {
            Assert.Equal(["tinyasr"], Search("Kazakh"));
            var results = _app.Page.Items;

            for (var tick = 0; tick < 3; tick++) _app.Page.RefreshCommand.Execute(null);
            Assert.Same(results, _app.Page.Items);

            Choose("Kazakh");
            await _app.Page.PrepareCommand.ExecuteAsync(Shown);
            _app.Page.SetActiveCommand.Execute(Shown);

            Assert.Equal("Kazakh", _app.Page.SearchText);
            Assert.Same(results, _app.Page.Items);
            Assert.True(Shown.IsActive);
        }

        [Fact]
        public void TheOtherTabsShowEverythingAndTheSearchIsThereOnReturn()
        {
            var all = _app.Page.Items.Select(card => card.Key).ToArray();
            Search("Ukrainian");

            _app.Page.CategoryIndex = 1;
            Assert.False(_app.Page.CanSearch);
            Assert.Equal(all, _app.Page.Items.Select(card => card.Key));

            _app.Page.CategoryIndex = 2;
            Assert.False(_app.Page.CanSearch);
            Assert.False(_app.Page.HasNoSearchResults);
            Assert.False(_app.Page.HasNoModels);

            _app.Page.CategoryIndex = 0;
            Assert.True(_app.Page.CanSearch);
            Assert.Equal("Ukrainian", _app.Page.SearchText);
            Assert.Equal(["tinyasr"], _app.Page.Items.Select(card => card.Key).Where(key => key == "tinyasr"));
            Assert.True(_app.Page.Items.Count < all.Length);
        }

        [Fact]
        public void NoResultsSaysSoAndClearBringsTheCardsBack()
        {
            var all = _app.Page.Items.Select(card => card.Key).ToArray();

            Assert.Empty(Search(" klingon "));
            Assert.True(_app.Page.HasNoSearchResults);
            Assert.False(_app.Page.HasNoModels);
            Assert.Equal("No models match “klingon”", _app.Page.NoSearchResultsTitle);

            _app.Page.ClearSearchCommand.Execute(null);
            Assert.Equal("", _app.Page.SearchText);
            Assert.False(_app.Page.HasSearchText);
            Assert.False(_app.Page.HasNoSearchResults);
            Assert.Equal(all, _app.Page.Items.Select(card => card.Key));
        }

        [Fact]
        public void ThePageHasItsSearchAboveTheCards()
        {
            var page = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "Pages", "ModelsPage.xaml"));
            var search = page.IndexOf("AutomationId=\"ModelsSearchBox\"", StringComparison.Ordinal);
            Assert.InRange(search, 0, page.IndexOf("x:Name=\"ModelList\"", StringComparison.Ordinal));
            Assert.Contains("PlaceholderText=\"Search models or languages\"", page);
            Assert.Contains("ViewModel.CanSearch", page);
            foreach (var id in new[] { "ModelsSearchClear", "ModelsNoSearchResults", "ModelsNoResultsClear" })
                Assert.Contains($"AutomationId=\"{id}\"", page);
        }

        /// <summary>The app's own objects over one profile folder. A second one over the same folder is a restart.</summary>
        private sealed class App : IDisposable
        {
            private readonly WinUiLibraryContext _library;

            public App(string path, Downloads downloads)
            {
                _library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(path));
                Settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
                Models = new WinUiModelsContext(_library, Settings, selected => new TranscriptionModelLifecycleService(downloads, selected));
                Page = new ModelsPageViewModel(Models, Settings, new Inline(), Dialogs);
            }

            public Yes Dialogs { get; } = new();
            public WinUiSettingsContext Settings { get; }
            public WinUiModelsContext Models { get; }
            public ModelsPageViewModel Page { get; }

            public void Dispose()
            {
                Page.Dispose();
                Models.Dispose();
                _library.Dispose();
            }
        }

        private sealed class Downloads : ITranscriptionModelOperations
        {
            public HashSet<string> Installed { get; } = [];
            public List<string> Prepared { get; } = [];
            public bool RuntimeAvailable => true;
            public bool IsVerified(TranscriptionModelDefinition model) => Installed.Contains(model.Id);
            /// <summary>Bytes on disk that do not make a model ready.</summary>
            public Dictionary<string, long> Unusable { get; } = [];
            public long DiskSizeBytes(TranscriptionModelDefinition model) =>
                IsVerified(model) ? 1024 : Unusable.GetValueOrDefault(model.Id);

            public Task PrepareAsync(TranscriptionModelDefinition model, IProgress<ModelDownloadProgress>? progress, CancellationToken cancellationToken)
            {
                Prepared.Add(model.Id);
                Installed.Add(model.Id);
                return Task.CompletedTask;
            }

            public Task VerifyAsync(TranscriptionModelDefinition model, IProgress<ModelDownloadProgress>? progress, CancellationToken cancellationToken) => Task.CompletedTask;

            public Task DeleteAsync(TranscriptionModelDefinition model, CancellationToken cancellationToken)
            {
                Installed.Remove(model.Id);
                Unusable.Remove(model.Id);
                return Task.CompletedTask;
            }
        }

        private sealed class Inline : IUiDispatcher
        {
            public bool HasThreadAccess => true;
            public bool TryEnqueue(Action callback) { callback(); return true; }
            public Task EnqueueAsync(Action callback, CancellationToken cancellationToken = default) { callback(); return Task.CompletedTask; }
        }

        private sealed class Yes : IAppDialogService
        {
            public Task ShowInfoAsync(string message, string title, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task ShowWarningAsync(string message, string title, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public string? Confirmed { get; private set; }
            public Task<AppDialogChoice> ConfirmAsync(string message, string title, CancellationToken cancellationToken = default)
            {
                Confirmed = message;
                return Task.FromResult(AppDialogChoice.Primary);
            }
        }
    }
}
