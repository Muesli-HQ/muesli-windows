using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Muesli.Windows.Tests;

public sealed class NanoRuntimeTests
{
    [Fact]
    public void EveryCompiledInstructionFamilyIsRequiredBeforeLoadingNativeCode()
    {
        const NanoInstructions all = NanoInstructions.Fast;
        Assert.True(NanoRuntime.Supports(Architecture.X64, all));
        foreach (var bit in Enum.GetValues<NanoInstructions>())
        {
            if (bit == NanoInstructions.None) continue;
            Assert.False(NanoRuntime.Supports(Architecture.X64, all & ~bit));
        }
        foreach (var architecture in new[] { Architecture.X86, Architecture.Arm, Architecture.Arm64 })
            Assert.False(NanoRuntime.Supports(architecture, all));
    }

    [Fact]
    public void OtherAsrModelsKeepTheirExistingBackendAndFiles()
    {
        foreach (var model in TranscriptionModelCatalog.Models)
        {
            if (model.Id == TranscriptionModelCatalog.RecommendedModelId) continue;
            Assert.Same(model, NanoRuntime.SelectPack(model));
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(8, 4)]
    [InlineData(32, 6)]
    public void ThreadBudgetIsBounded(int cores, int threads) =>
        Assert.Equal(threads, NativeOfflineAsrClient.NanoThreads(cores));

    [Fact]
    public void ReceiptNeverAllowsTruncatedWeights()
    {
        using var tmp = new TestDirectory();
        var path = Path.Combine(tmp.Path, NanoModelPack.FileName);
        File.WriteAllText(path, "GGUF");
        using var input = NanoVerification.Open(path);
        Assert.Throws<InvalidDataException>(() => NanoVerification.Verify(input, Path.Combine(tmp.Path, "receipt")));
    }

    [Fact]
    public void MissingRuntimeIsUnavailableEvenOnFastCpus()
    {
        using var empty = new TestDirectory();
        Assert.Equal(nint.Zero, NanoRuntime.LoadFromDirectory(empty.Path));
    }

    [Theory]
    [InlineData(16321)]
    [InlineData(51511)]
    public void NativeMelMatchesManagedFeaturesIncludingPartialVectorTails(int length)
    {
        if (!NanoRuntime.Available) return;
        var samples = new float[length];
        var random = new Random(42);
        for (int i = 0; i < samples.Length; i++)
            samples[i] = random.NextSingle() - 0.5f;

        var expected = NemoLogMelFeatures.Compute(samples, out int frames);
        var actual = NanoFeatures.Extract(samples, out int nativeFrames);
        Assert.Equal(frames, nativeFrames);
        Assert.Equal(expected.Length, actual.Length);
        Assert.InRange(expected.Zip(actual, (x, y) => Math.Abs(x - y)).Max(), 0f, 0.0001f);
    }

    // Run in a fresh test process for each backend. No downloads or profile changes.
    [NanoIntegrationFact]
    public async Task TranscribesDictationAndTimedAudioWithTheSelectedBackend()
    {
        var expected = Environment.GetEnvironmentVariable("MUESLI_NANO_TEST_BACKEND");
        Assert.True(expected is "ggml" or "onnx");
        var ggml = expected == "ggml";
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, NanoRuntime.FileName)));
        var legacy = TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.RecommendedModelId);
        var model = NanoRuntime.SelectPack(legacy);
        Assert.Equal(ggml, NanoModelPack.IsGguf(model));
        Assert.Equal(ggml, NanoRuntime.Available);
        NativeOfflineAsrClient.NanoFactory = (file, threads) => new NanoGgml(file, threads);
        try
        {
            using var client = new NativeOfflineAsrClient(model);
            Assert.True(client.IsModelVerified);
            await client.InitializeAsync();
            Assert.Equal(ggml, client.IsGgmlLoaded);
            var file = Environment.GetEnvironmentVariable("MUESLI_NANO_TEST_WAV")!;
            var dictation = await client.TranscribeAsync(await File.ReadAllBytesAsync(file), false);
            Assert.False(string.IsNullOrWhiteSpace(dictation.Text));
            var timed = await client.TranscribeFileAsync("Test", file, timeWords: true);
            Assert.False(string.IsNullOrWhiteSpace(timed.Text));
            Assert.NotEmpty(timed.Segments!);
            using var process = Process.GetCurrentProcess();
            Assert.Equal(ggml, process.Modules.Cast<ProcessModule>()
                .Any(m => string.Equals(m.ModuleName, NanoRuntime.FileName, StringComparison.OrdinalIgnoreCase)));
        }
        finally { NativeOfflineAsrClient.NanoFactory = null; }
    }

    private sealed class NanoIntegrationFactAttribute : FactAttribute
    {
        public NanoIntegrationFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MUESLI_NANO_TEST_BACKEND")))
                Skip = "Requires cached Nano models, the packaged DLL and a speech fixture.";
        }
    }
}
