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

        /// <summary>The app's own objects over one profile folder. A second one over the same folder is a restart.</summary>
        private sealed class App : IDisposable
        {
            private readonly WinUiLibraryContext _library;

            public App(string path, Downloads downloads)
            {
                _library = new WinUiLibraryContext(MuesliProfilePaths.Isolated(path));
                Settings = new WinUiSettingsContext(_library, new InMemorySecretStore());
                Models = new WinUiModelsContext(_library, Settings, selected => new TranscriptionModelLifecycleService(downloads, selected));
                Page = new ModelsPageViewModel(Models, Settings, new Inline(), new Yes());
            }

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
            public long DiskSizeBytes(TranscriptionModelDefinition model) => IsVerified(model) ? 1024 : 0;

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
            public Task<AppDialogChoice> ConfirmAsync(string message, string title, CancellationToken cancellationToken = default) => Task.FromResult(AppDialogChoice.Primary);
        }
    }
}
