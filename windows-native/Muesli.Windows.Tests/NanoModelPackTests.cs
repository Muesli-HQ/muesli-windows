using System.IO;

namespace Muesli.Windows.Tests;

public sealed class NanoModelPackTests
{
    private static TranscriptionModelDefinition Legacy =>
        TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.RecommendedModelId);

    [Fact]
    public void SinglePinnedFileKeepsUserSelectionAndNeverAliasesOnnx()
    {
        var current = Legacy;
        var pack = NanoModelPack.Gguf(current);
        Assert.Equal(current.Id, pack.Id);
        Assert.Equal(current.Language, pack.Language);
        Assert.Equal(current.DisplayName, pack.DisplayName);
        Assert.Equal(current.Kind, pack.Kind);
        Assert.NotEqual(current.ModelPath, pack.ModelPath);
        Assert.NotEqual(current.ResumePath, pack.ResumePath);
        Assert.True(PinnedModelFileDownloader.IsImmutableSource(pack.PinnedFileBaseUrl));
        Assert.Equal(pack.PinnedFileBaseUrl + "/" + NanoModelPack.FileName, pack.ArchiveUrl);
        Assert.Equal(NanoModelPack.FileName, Assert.Single(pack.RequiredFiles));
        Assert.Equal(NanoModelPack.Digest, pack.RequiredFileSha256[NanoModelPack.FileName]);
        Assert.True(NanoModelPack.IsGguf(pack));
        Assert.False(NanoModelPack.IsGguf(current));
        Assert.False(NanoModelPack.IsGguf(pack with { ArchiveSha256 = new string('0', 64) }));
        Assert.Throws<ArgumentException>(() => NanoModelPack.Gguf(TranscriptionModelCatalog.Get(null)));
        Assert.Equal(current, Legacy);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void OnlyAnExistingSelectionNeedsStaging(bool selected, bool ready, bool adopted, bool defer)
    {
        using var profile = new TestDirectory();
        var marker = NanoModelPack.Preference(profile.Path);
        if (adopted) File.WriteAllText(marker, NanoModelPack.Digest);
        Assert.Equal(!defer, NanoModelPack.UseGgufForSession(profile.Path, selected, () => ready));
        Assert.Equal(!defer, File.Exists(marker));
    }

    [Fact]
    public void SelectingNanoLaterAndDeletingGgufNeverRestagesFromRetainedOnnx()
    {
        using var profile = new TestDirectory();
        using var cache = new TestDirectory();
        var legacy = Path.Combine(cache.Path, "onnx");
        Directory.CreateDirectory(legacy);
        bool HasLegacy() => Directory.Exists(legacy);
        Assert.True(NanoModelPack.UseGgufForSession(profile.Path, false, HasLegacy));

        var gguf = Path.Combine(cache.Path, NanoModelPack.Folder);
        Directory.CreateDirectory(gguf);
        File.WriteAllText(Path.Combine(gguf, NanoModelPack.FileName), "fixture");
        Directory.Delete(gguf, recursive: true);

        Assert.True(HasLegacy());
        Assert.True(NanoModelPack.UseGgufForSession(profile.Path, true,
            () => throw new InvalidOperationException("An adopted profile must skip legacy discovery.")));
        Assert.False(Directory.Exists(gguf));
        Assert.Equal(NanoModelPack.Digest, File.ReadAllText(NanoModelPack.Preference(profile.Path)));
    }

    [Fact]
    public async Task RolloutRequiresSuccessfulProbeAndHonorsCancellation()
    {
        using var profile = new TestDirectory();
        var marker = NanoModelPack.Preference(profile.Path);
        var pack = NanoModelPack.Gguf(Legacy);
        await Assert.ThrowsAsync<InvalidDataException>(() => NanoModelPack.StageAsync(pack, profile.Path,
            _ => throw new InvalidDataException(), default));
        Assert.False(File.Exists(marker));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NanoModelPack.StageAsync(pack, profile.Path,
            _ => { cts.Cancel(); return Task.CompletedTask; }, cts.Token));
        Assert.False(File.Exists(marker));
        await NanoModelPack.StageAsync(pack, profile.Path, _ =>
        {
            Assert.False(File.Exists(marker));
            return Task.CompletedTask;
        }, default);
        Assert.True(File.Exists(marker));
    }
}
