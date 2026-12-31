using System.Security.Cryptography;
using SharpCompress.Archives;
using Xunit.Abstractions;

namespace Muesli.Windows.Tests;

/// <summary>
/// The real models on the CPU, through the shipping client. MUESLI_TINYASR_OFFICIAL names a folder with the
/// sherpa-onnx archives and their extracted folders. MUESLI_TINYASR_FIXTURES names one with the community pack
/// in <c>int8/en-ru-uk</c> and synthetic English WAVs in <c>audio</c>. Models are copied to a temporary folder
/// first, so neither the inputs nor the user's model cache is changed. The speech comes with each archive.
/// </summary>
/// <remarks>These check that a language is decoded at all and in its own script. They do not measure accuracy.</remarks>
public sealed class TinyAsrModelTests(ITestOutputHelper output)
{
    private static string Official(string name) => Path.Combine(Environment.GetEnvironmentVariable("MUESLI_TINYASR_OFFICIAL")!, name);
    private static string Audio(string name) => Path.Combine(Environment.GetEnvironmentVariable("MUESLI_TINYASR_FIXTURES")!, "audio", $"{name}.wav");

    [QualificationFact("MUESLI_TINYASR_OFFICIAL", "MUESLI_TINYASR_FIXTURES")]
    public Task Japanese_korean_and_the_baltic_languages_are_transcribed() => TranscribeEach(
        ("ja", "ja", "うちの中学は"),
        ("ko", "3", "주민등록증을"),
        ("lt", "0", "Ant piramidžių"),
        ("lv", "0", "2002. gadā"));

    [QualificationFact("MUESLI_TINYASR_OFFICIAL", "MUESLI_TINYASR_FIXTURES")]
    public Task Kazakh_kyrgyz_thai_and_lao_are_transcribed() => TranscribeEach(
        ("kk", "0", "АҚШ-тың гимнастика"),
        ("ky", "0", "Спектрдин башка"),
        ("th", "0", "ผู้เชี่ยวชาญ"),
        ("lo", "0", "1963"));

    [QualificationFact("MUESLI_TINYASR_OFFICIAL", "MUESLI_TINYASR_FIXTURES")]
    public Task Both_chinese_scripts_french_and_german_are_transcribed() => TranscribeEach(
        ("zh-hans", "0", "这并不是告别"),
        ("zh-hant", "0", "這並不是告別"),
        ("fr", "0", "terrain montagneux"),
        ("de", "0", "Für die besten Aussichten auf Hongkong"));

    [QualificationFact("MUESLI_TINYASR_OFFICIAL", "MUESLI_TINYASR_FIXTURES")]
    public Task English_italian_portuguese_and_spanish_are_transcribed() => TranscribeEach(
        ("en", "0", "slow communication channels"),
        ("it", "0", "Il blog è uno strumento"),
        ("pt", "0", "Segundo informações"),
        ("es", "0", "Se recomienda enfáticamente a los viajeros"));

    [QualificationFact("MUESLI_TINYASR_OFFICIAL")]
    public async Task Every_archive_is_the_pinned_one()
    {
        var models = TranscriptionModelCatalog.Models.Where(model => model.Kind == NativeAsrModelKind.TinyAsr && model.PinnedFileBaseUrl is null).ToList();
        Assert.Equal(16, models.Count);
        await Parallel.ForEachAsync(models, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (model, token) =>
        {
            await using var stream = File.OpenRead(Official(model.DirectoryName + ".tar.bz2"));
            Assert.Equal(model.ArchiveSha256, Convert.ToHexString(await SHA256.HashDataAsync(stream, token)));
        });
    }

    /// <summary>The installer moves the one folder it expects in the archive, so a verified model must come out of it.</summary>
    [QualificationFact("MUESLI_TINYASR_OFFICIAL")]
    public async Task An_archive_unpacks_into_the_model_folder()
    {
        using var directory = new TestDirectory();
        var english = TranscriptionModelCatalog.GetRequired("tinyasr-en");
        using (var archive = ArchiveFactory.OpenArchive(Official(english.DirectoryName + ".tar.bz2"), null))
        {
            SafeArchiveExtractor.ExtractSafely(archive, directory.Path, CancellationToken.None);
        }

        Assert.Equal([directory.File(english.DirectoryName)], Directory.EnumerateFileSystemEntries(directory.Path));
        using var client = new NativeOfflineAsrClient(english with { DirectoryName = directory.File(english.DirectoryName) });
        await client.VerifyModelAsync();
        Assert.True(client.IsModelVerified);
    }

    /// <summary>Long audio is decoded in chunks: its last words arrive, timed on the whole recording.</summary>
    [QualificationFact("MUESLI_TINYASR_OFFICIAL", "MUESLI_TINYASR_FIXTURES")]
    public async Task A_long_english_recording_keeps_its_last_words_and_times()
    {
        using var directory = new TestDirectory();
        using var client = await Load("tinyasr-en", directory);

        var result = await client.TranscribeFileAsync("Meeting", Audio("long"));

        output.WriteLine($"{result.Text}\n{result.Diagnostic}");
        Assert.StartsWith("The product team met this morning to review the new release.", result.Text, StringComparison.Ordinal);
        Assert.EndsWith("first page of the guide.", result.Text, StringComparison.Ordinal);
        Assert.Contains("token-aligned", result.Diagnostic, StringComparison.Ordinal);
        Assert.InRange(result.Segments![^1].EndMs, result.DurationMs - 4_000, result.DurationMs);
    }

    /// <summary>
    /// There is no Russian or Ukrainian recording here, so this checks the switch, not their words. The model
    /// often leaves English out in these languages, but not in this recording.
    /// </summary>
    [QualificationFact("MUESLI_TINYASR_FIXTURES")]
    public async Task Russian_and_ukrainian_use_the_same_loaded_model()
    {
        using var directory = new TestDirectory();
        try
        {
            using var client = await Load(TranscriptionModelCatalog.TinyAsrRussianUkrainianModelId, directory);
            foreach (var language in new[] { "ru", "uk", "ru" })
            {
                TranscriptionLanguageSelection.Apply(new Dictionary<string, string> { [TranscriptionModelCatalog.TinyAsrRussianUkrainianModelId] = language });
                var result = await client.TranscribeFileAsync("Dictation", Audio("numbers"));
                output.WriteLine($"{language}: {result.Text}");
                Assert.Contains("425", result.Text, StringComparison.Ordinal);
                Assert.Contains($"Language mode: {language}", result.Diagnostic, StringComparison.Ordinal);
                Assert.Contains("Model instance reused: True", result.Diagnostic, StringComparison.Ordinal);
                await CheckSilence(client);
            }
        }
        finally
        {
            TranscriptionLanguageSelection.Reset();
        }
    }

    private async Task TranscribeEach(params (string Language, string Recording, string Expected)[] cases)
    {
        foreach (var (language, recording, expected) in cases)
        {
            using var directory = new TestDirectory();
            var model = TranscriptionModelCatalog.GetRequired($"tinyasr-{language}");
            using var client = await Load(model.Id, directory);

            var result = await client.TranscribeFileAsync("Dictation", Official(Path.Combine(model.DirectoryName, "test_wavs", $"{recording}.wav")));

            output.WriteLine($"{language}: {result.Text}");
            Assert.Contains(expected, result.Text, StringComparison.Ordinal);
            Assert.DoesNotMatch("<|\u2581|\"", result.Text);
            Assert.Contains("Backend: cpu", result.Diagnostic, StringComparison.Ordinal);
            Assert.Contains($"Language mode: {language}", result.Diagnostic, StringComparison.Ordinal);
            Assert.All(result.Segments!, segment => Assert.InRange(segment.EndMs, 1, result.DurationMs));
            await CheckSilence(client);
        }
    }

    private static async Task CheckSilence(NativeOfflineAsrClient client)
    {
        foreach (var name in new[] { "silence", "key-click" })
        {
            Assert.Equal("", (await client.TranscribeAsync(await File.ReadAllBytesAsync(Audio(name)), timeWords: false)).Text);
        }
    }

    /// <summary>A verified, loaded client over a copy of the model's required files.</summary>
    private async Task<NativeOfflineAsrClient> Load(string id, TestDirectory directory)
    {
        var model = TranscriptionModelCatalog.GetRequired(id);
        var source = model.PinnedFileBaseUrl is null
            ? Official(model.DirectoryName)
            : Path.Combine(Environment.GetEnvironmentVariable("MUESLI_TINYASR_FIXTURES")!, "int8");
        foreach (var file in model.RequiredFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(directory.File(file))!);
            File.Copy(Path.Combine(source, file), directory.File(file));
        }

        var client = new NativeOfflineAsrClient(model with { DirectoryName = directory.Path });
        await client.VerifyModelAsync();
        output.WriteLine((await client.InitializeAsync()).Diagnostic);
        return client;
    }
}
