using System.IO;

namespace Muesli.Windows.Services;

/// <summary>Two download manifests for one preference. A running process never switches
/// the backing files of an already loaded recognizer.</summary>
internal static class NanoModelPack
{
    internal const string FileName = "cohere-transcribe-2.0-nano-Q4_K_M.gguf";
    internal const string Digest = "96685BB54510D43E6CD7C729D02931A232466721CC4DE3CEC5D5D4F3438BCF81";
    internal const long Bytes = 334728224;
    internal const string Folder = "cohere-transcribe-2.0-nano-gguf-q4-k-m";
    private const string Source = "https://huggingface.co/handy-computer/cohere-transcribe-2.0-nano-gguf/resolve/e964315c3683c5c767418452ccce0819f455ac11";

    internal static bool IsGguf(TranscriptionModelDefinition model) =>
        model.Id == TranscriptionModelCatalog.RecommendedModelId && model.DirectoryName == Folder &&
        model.ArchiveSha256 == Digest && model.RequiredFileSha256.Count == 1 &&
        model.RequiredFileSha256.TryGetValue(FileName, out var hash) && hash == Digest;

    internal static TranscriptionModelDefinition Gguf(TranscriptionModelDefinition legacy)
    {
        if (legacy.Id != TranscriptionModelCatalog.RecommendedModelId || legacy.Kind != NativeAsrModelKind.CohereTranscribe2)
            throw new ArgumentException("Expected the Cohere Transcribe 2 Nano model.", nameof(legacy));
        return legacy with
        {
            DirectoryName = Folder,
            SizeLabel = "335 MB download · ~335 MB installed",
            ArchiveUrl = $"{Source}/{FileName}",
            ArchiveSha256 = Digest,
            RequiredFileSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [FileName] = Digest },
            PinnedFileBaseUrl = Source
        };
    }

    // This small preference survives explicit removal of the weights. Otherwise the next
    // launch would rediscover another lane's ONNX cache and undo the user's deletion.
    internal static string Preference(string profile) => Path.Combine(profile, ".nano-gguf-v1");

    // Decide once per profile, even if Nano is first selected later in this session.
    // Only the upgrade path waits for a successful probe before recording adoption.
    internal static bool UseGgufForSession(string profile, bool selected, Func<bool> legacyReady)
    {
        if (File.Exists(Preference(profile))) return true;
        if (selected && legacyReady()) return false;
        MarkAdopted(profile);
        return true;
    }

    internal static async Task StageAsync(TranscriptionModelDefinition target, string profile,
        Func<CancellationToken, Task> installAndProbe, CancellationToken token)
    {
        if (!IsGguf(target)) throw new ArgumentException("Expected the pinned Nano GGUF.", nameof(target));
        token.ThrowIfCancellationRequested();
        await installAndProbe(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        MarkAdopted(profile);
    }

    private static void MarkAdopted(string profile)
    {
        string path = Preference(profile);
        if (File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(Digest);
    }
}
