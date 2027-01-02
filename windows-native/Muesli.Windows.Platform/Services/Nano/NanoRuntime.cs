using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Muesli.Windows.Services;

[Flags]
internal enum NanoInstructions
{
    None = 0, Sse42 = 1, Popcnt = 2, Avx = 4, Avx2 = 8, Fma = 16, F16C = 32,
    Fast = Sse42 | Popcnt | Avx | Avx2 | Fma | F16C
}

/// <summary>Resolve one CPU backend per process before choosing a model manifest.
/// Loading the optimized DLL, even just to probe it, requires a compatible host.</summary>
public static class NanoRuntime
{
    internal const string FileName = "MuesliNanoAvx2.dll";
    private static readonly Lazy<nint> NativeModule = new(Load);
    internal static bool Available => NativeModule.Value != 0;
    internal static nint Module => Available ? NativeModule.Value :
        throw new PlatformNotSupportedException("Cohere Nano GGML requires the x64 AVX2 runtime.");

    internal static TranscriptionModelDefinition SelectPack(TranscriptionModelDefinition model) =>
        model.Id == TranscriptionModelCatalog.RecommendedModelId &&
        model.Kind == NativeAsrModelKind.CohereTranscribe2 && Available
            ? NanoModelPack.Gguf(model) : model;

    internal static bool Supports(Architecture architecture, NanoInstructions features) =>
        architecture == Architecture.X64 && (features & NanoInstructions.Fast) == NanoInstructions.Fast;

    public static void Configure(string profile, Action<string> log, CancellationToken token, bool selected)
    {
        var legacy = TranscriptionModelCatalog.GetRequired(TranscriptionModelCatalog.RecommendedModelId);
        var pack = SelectPack(legacy);
        if (!NanoModelPack.IsGguf(pack))
        {
            log("Cohere Nano selected ONNX. No compatible AVX2 library.");
            return;
        }

        NativeOfflineAsrClient.NanoFactory = (file, threads) =>
        {
            var nano = new NanoGgml(file, threads);
            log($"Cohere Nano GGML ready. variant=Avx2 workers={threads} reusedVerification={nano.ReusedVerification} verificationMs={nano.VerificationMs:F2}");
            return nano;
        };
        bool useGguf;
        try
        {
            useGguf = NanoModelPack.UseGgufForSession(profile, selected,
                () => TranscriptionModelReadiness.IsVerified(legacy));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Nano profile preference unavailable ({ex.GetType().Name}). Keeping ONNX for this session.");
            return;
        }
        if (useGguf)
        {
            TranscriptionModelCatalog.SelectNanoPack(pack);
            log("Cohere Nano GGML enabled for compatible x64 CPU.");
            return;
        }

        // Keep the working ONNX session while staging its replacement. Another installed
        // package may still use those files. Keep that shared cache intact. Deleting Nano stops
        // this work here; in another process, the missing ONNX install does.
        NanoModelPack.MigratingProfile = profile;
        _ = NanoStaging.Start(async stop =>
        {
            try
            {
                await NanoModelPack.StageAsync(pack, profile, async cancellation =>
                {
                    using var client = new NativeOfflineAsrClient(pack)
                    {
                        StillWanted = () => TranscriptionModelReadiness.IsVerified(legacy)
                    };
                    await client.PrepareModelAsync(cancellationToken: cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    if (!client.IsModelVerified) throw new InvalidDataException("Missing verified GGUF.");
                    await client.InitializeAsync();
                    if (!client.IsGgmlLoaded) throw new InvalidOperationException("Nano probe failed.");
                }, stop);
                log("Cohere Nano GGML staged and warmed for next launch.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log($"Nano GGUF preparation deferred ({ex.GetType().Name}). This session stays on ONNX.");
            }
        }, token);
    }

    private static nint Load() => LoadFromDirectory(AppContext.BaseDirectory);

    internal static nint LoadFromDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows() || !X86Base.IsSupported) return 0;

        // IsSupported also respects OS vector-state support and .NET feature masks.
        // F16C has no dedicated .NET intrinsic class and also requires usable AVX.
        var features = NanoInstructions.None;
        if (Sse42.IsSupported) features |= NanoInstructions.Sse42;
        if (Popcnt.IsSupported) features |= NanoInstructions.Popcnt;
        if (Avx.IsSupported) features |= NanoInstructions.Avx;
        if (Avx2.IsSupported) features |= NanoInstructions.Avx2;
        if (Fma.IsSupported) features |= NanoInstructions.Fma;
        if ((X86Base.CpuId(1, 0).Ecx & (1 << 29)) != 0) features |= NanoInstructions.F16C;

        if (!Supports(RuntimeInformation.ProcessArchitecture, features)) return 0;
        string path = Path.Combine(directory, FileName);
        if (!NativeLibrary.TryLoad(path, out var module)) return 0;
        // On incomplete upgrades use the ONNX catalog, before downloading any GGUF.
        foreach (var symbol in new[] { "nano_open", "nano_close", "nano_piece", "nano_run", "mk_mel" })
        {
            if (NativeLibrary.TryGetExport(module, symbol, out _)) continue;
            NativeLibrary.Free(module);
            return 0;
        }
        return module;
    }
}
