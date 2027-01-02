using System.IO;
using Muesli.Windows.Services.Persistence;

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

    /// <summary>Every format stored under this model's ID, this session's first. Other models have one.</summary>
    internal static IReadOnlyList<TranscriptionModelDefinition> Packs(TranscriptionModelDefinition model) =>
        !model.HasTwoFormats ? [model]
        : IsGguf(model) ? [model, TranscriptionModelCatalog.NanoOnnx]
        : [model, Gguf(model)];

    /// <summary>The installed and the unfinished-download folder of every format.</summary>
    internal static IEnumerable<string> Folders(TranscriptionModelDefinition model) =>
        Packs(model).SelectMany(pack => new[] { pack.ModelPath, pack.ResumePath });

    /// <summary>
    /// Removes both formats. The caller holds the setup lock. A file in use does not stop the rest from
    /// being removed, and links are removed without touching what they point to.
    /// </summary>
    internal static void DeleteFiles(TranscriptionModelDefinition model)
    {
        // A later install in another profile must not undo an explicit deletion.
        var failure = Try(ForgetOnnxDownload);
        // Verification goes first, for both formats. If the deletion is then interrupted, no session or
        // other install treats what is left as an install, or as a reason to prepare the GGUF again.
        foreach (var pack in Packs(model))
        {
            if (!Directory.Exists(pack.ModelPath) || LibraryFiles.IsLinkedDirectory(pack.ModelPath)) continue;
            var stamp = Path.Combine(pack.ModelPath, NativeOfflineAsrClient.VerificationStampName);
            // Always attempt both removals, even when the first stamp is locked.
            var left = Try(() => File.Delete(stamp));
            failure ??= left;
        }

        foreach (var folder in Folders(model).Where(Directory.Exists))
        {
            var left = Remove(new DirectoryInfo(folder));
            failure ??= left;
        }

        if (failure is not null)
        {
            throw new IOException(
                $"Some {model.DisplayName} files could not be removed. They may be in use. Close any other program using them, such as a second copy of Muesli, then try again.",
                failure);
        }
    }

    private static Exception? Remove(DirectoryInfo folder)
    {
        Exception? failure = null;
        if (!LibraryFiles.IsLink(folder.Attributes))
        {
            failure = Try(() =>
            {
                foreach (var entry in folder.GetFileSystemInfos())
                {
                    var left = entry is DirectoryInfo nested ? Remove(nested) : Try(entry.Delete);
                    failure ??= left;
                }
            }) ?? failure;
        }

        // Not recursive: this removes an emptied folder, or a link itself.
        var kept = Try(folder.Delete);
        return failure ?? kept;
    }

    private static Exception? Try(Action delete)
    {
        try
        {
            delete();
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception;
        }
    }

    // This small preference survives explicit removal of the weights. Otherwise the next
    // launch would rediscover another lane's ONNX cache and undo the user's deletion.
    // It means "adopted" unless it holds OnnxDownloaded.
    internal static string Preference(string profile) => Path.Combine(profile, ".nano-gguf-v1");

    private const string OnnxDownloaded = "onnx";

    /// <summary>The profile of a session that stays on ONNX while the GGUF is prepared. Null in any
    /// other session, including on processors that only run ONNX.</summary>
    internal static string? MigratingProfile { get; set; }

    // Decide once per profile, even if Nano is first selected later in this session.
    // Only the upgrade path waits for a successful probe before recording adoption.
    internal static bool UseGgufForSession(string profile, bool selected, Func<bool> legacyReady)
    {
        if (KeepsOnnx(profile))
        {
            // Downloaded on purpose, so it counts even while another model is selected.
            if (legacyReady()) return false;
        }
        else if (File.Exists(Preference(profile))) return true;
        else if (selected && legacyReady()) return false;
        MarkAdopted(profile);
        return true;
    }

    /// <summary>
    /// After the user downloaded ONNX in a migrating session: the next launch starts from those weights
    /// and upgrades again. A successful upgrade or a deletion ends this.
    /// </summary>
    internal static void RememberOnnxDownload(TranscriptionModelDefinition model)
    {
        if (MigratingProfile is not { } profile || !model.HasTwoFormats || IsGguf(model) ||
            !TranscriptionModelReadiness.IsVerified(model)) return;
        // The download itself succeeded, so a profile that cannot be written does not fail it.
        _ = Try(() => ModelDownloadCoordinator.WriteAtomically(Preference(profile), OnnxDownloaded));
    }

    private static void ForgetOnnxDownload()
    {
        if (MigratingProfile is { } profile) MarkAdopted(profile);
    }

    private static bool KeepsOnnx(string profile)
    {
        var marker = new FileInfo(Preference(profile));
        return marker.Exists && !LibraryFiles.IsLink(marker.Attributes) && marker.Length == OnnxDownloaded.Length &&
            File.ReadAllText(marker.FullName) == OnnxDownloaded;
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
        if (File.Exists(path) && !KeepsOnnx(profile)) return;
        ModelDownloadCoordinator.WriteAtomically(path, Digest);
    }
}
