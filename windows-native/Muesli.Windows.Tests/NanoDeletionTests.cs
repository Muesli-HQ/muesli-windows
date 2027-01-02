namespace Muesli.Windows.Tests;

/// <summary>
/// Deleting Nano against real files in a temporary model cache. The weights are a few bytes each with a
/// matching verification stamp, which is all readiness looks at. Nothing is downloaded: every staging
/// here is stopped before it could be. The cache is chosen by a process-wide variable, so these tests
/// run on their own.
/// </summary>
[Collection(TimingSensitiveCollection.Name)]
public sealed class NanoDeletionTests : IDisposable
{
    private const string NanoId = TranscriptionModelCatalog.RecommendedModelId;
    private const string CacheVariable = "MUESLI_NATIVE_ASR_CACHE";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly TestDirectory _cache = new();
    private readonly TestDirectory _profile = new();
    private readonly string? _previousCache = Environment.GetEnvironmentVariable(CacheVariable);
    private readonly NativeTranscriptionModelOperations _operations = new();

    public NanoDeletionTests() => Environment.SetEnvironmentVariable(CacheVariable, _cache.Path);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(CacheVariable, _previousCache);
        NanoModelPack.MigratingProfile = null;
        _cache.Dispose();
        _profile.Dispose();
    }

    private static TranscriptionModelDefinition Onnx => TranscriptionModelCatalog.NanoOnnx;
    private static TranscriptionModelDefinition Gguf => NanoModelPack.Gguf(Onnx);

    private static void Install(TranscriptionModelDefinition pack, int bytesPerFile)
    {
        var files = pack.RequiredFileSha256.Select(file =>
        {
            var info = new FileInfo(Path.Combine(pack.ModelPath, file.Key));
            info.Directory!.Create();
            File.WriteAllBytes(info.FullName, new byte[bytesPerFile]);
            info.Refresh();
            return new { Name = file.Key, Sha256 = file.Value, info.Length, LastWriteTimeUtcTicks = info.LastWriteTimeUtc.Ticks };
        }).ToList();
        File.WriteAllText(
            Path.Combine(pack.ModelPath, NativeOfflineAsrClient.VerificationStampName),
            JsonSerializer.Serialize(new { pack.ArchiveSha256, Files = files }));
        Assert.True(TranscriptionModelReadiness.IsVerified(pack));
    }

    private static void LeavePartialDownload(TranscriptionModelDefinition pack, int bytes)
    {
        Directory.CreateDirectory(pack.ResumePath);
        File.WriteAllBytes(Path.Combine(pack.ResumePath, "weights.part"), new byte[bytes]);
    }

    private static long BytesIn(params string[] folders) => folders
        .SelectMany(folder => Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        .Sum(file => new FileInfo(file).Length);

    private static void AssertNothingLeft() => Assert.All(NanoModelPack.Folders(Onnx), folder => Assert.False(Directory.Exists(folder), folder));

    private Task<FileStream> HoldSetupLock() => CrossProcessFileLock.AcquireAsync(
        Path.Combine(_cache.Path, $".muesli-{NanoId}-setup.lock"), Patience, default);

    /// <summary>What the next launch of a profile that has not adopted GGUF, with Nano selected, decides.</summary>
    private bool NextLaunchPreparesGgufAgain() =>
        NextLaunchUsesOnnx(selected: true);

    private bool NextLaunchUsesOnnx(bool selected) =>
        !NanoModelPack.UseGgufForSession(_profile.Path, selected, () => TranscriptionModelReadiness.IsVerified(Onnx));

    /// <summary>A session that stays on ONNX, with its upgrade finished (adopted) or not yet.</summary>
    private async Task StartMigratingSession(bool adopted)
    {
        NanoModelPack.MigratingProfile = _profile.Path;
        Install(Onnx, 64);
        if (adopted) await FinishUpgrade();
    }

    private Task FinishUpgrade() => NanoModelPack.StageAsync(Gguf, _profile.Path, _ =>
    {
        Install(Gguf, 512);
        return Task.CompletedTask;
    }, default);

    /// <summary>
    /// The model manager's Download, which finds the files in place once it gets the setup lock. They
    /// are missing when it is asked for, as for a real download.
    /// </summary>
    private async Task DownloadOnnx()
    {
        Task download;
        using (await HoldSetupLock())
        {
            download = _operations.PrepareAsync(Onnx, null, default);
            Install(Onnx, 64);
        }

        await download.WaitAsync(Patience);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnnxDownloadedAgainAfterADeletionIsUsedAtTheNextLaunchUntilTheUpgradeFinishes(bool adopted)
    {
        await StartMigratingSession(adopted);
        await _operations.DeleteAsync(Onnx, default);

        await DownloadOnnx();

        Assert.True(NextLaunchUsesOnnx(selected: false));
        // An upgrade that did not finish, for example offline, changes nothing.
        Assert.True(NextLaunchUsesOnnx(selected: false));
        Assert.True(NextLaunchUsesOnnx(selected: true));

        await FinishUpgrade();

        Assert.True(TranscriptionModelReadiness.IsVerified(Onnx));
        Assert.False(NextLaunchUsesOnnx(selected: true));
        Assert.Equal(NanoModelPack.Digest, File.ReadAllText(NanoModelPack.Preference(_profile.Path)));

        // Preparing what is already installed is not a download, so the upgrade stands.
        await _operations.PrepareAsync(Onnx, null, default);
        Assert.False(NextLaunchUsesOnnx(selected: true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OnnxFilesFromAnotherInstallDoNotUndoADeletion(bool adopted, bool downloadedAndDeletedAgain)
    {
        await StartMigratingSession(adopted);
        await _operations.DeleteAsync(Onnx, default);
        if (downloadedAndDeletedAgain)
        {
            await DownloadOnnx();
            await _operations.DeleteAsync(Onnx, default);
        }

        AssertNothingLeft();
        // Another install sharing the cache, not this profile's model manager.
        Install(Onnx, 64);

        // Check the selected case first. An unselected launch itself writes an adoption marker.
        Assert.False(NextLaunchUsesOnnx(selected: true));
        Assert.False(NextLaunchUsesOnnx(selected: false));
        Assert.False(Directory.Exists(Gguf.ModelPath));
    }

    [Fact]
    public async Task ADownloadOutsideAMigratingSessionIsNotRemembered()
    {
        await DownloadOnnx();

        Assert.False(File.Exists(NanoModelPack.Preference(_profile.Path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingFromEitherSessionRemovesBothFormatsAndNothingElse(bool ggufSession)
    {
        Install(Onnx, 64);
        Install(Gguf, 512);
        LeavePartialDownload(Onnx, 100);
        LeavePartialDownload(Gguf, 200);
        var other = TranscriptionModelCatalog.GetRequired("whisper-tiny-en");
        Install(other, 32);
        LeavePartialDownload(other, 16);
        var lookalike = Directory.CreateDirectory(Onnx.ModelPath + "-mine").FullName;
        File.WriteAllText(Path.Combine(lookalike, "notes.txt"), "keep");
        using var adopted = new TestDirectory();
        var marker = NanoModelPack.Preference(adopted.Path);
        File.WriteAllText(marker, NanoModelPack.Digest);
        var otherBytes = _operations.DiskSizeBytes(other);

        var session = ggufSession ? Gguf : Onnx;
        // Each folder once, whichever format the session uses.
        Assert.Equal(BytesIn([.. NanoModelPack.Folders(Onnx)]), _operations.DiskSizeBytes(session));

        await _operations.DeleteAsync(session, default);

        AssertNothingLeft();
        Assert.Equal(0, _operations.DiskSizeBytes(Onnx));
        Assert.Equal(0, _operations.DiskSizeBytes(Gguf));
        Assert.True(TranscriptionModelReadiness.IsVerified(other));
        Assert.Equal(otherBytes, _operations.DiskSizeBytes(other));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(lookalike, "notes.txt")));
        Assert.Equal(NanoModelPack.Digest, File.ReadAllText(marker));
        Assert.False(NextLaunchPreparesGgufAgain());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesOfTheOtherFormatAloneAreCountedAndDeleted(bool ggufSession)
    {
        var (session, other) = ggufSession ? (Gguf, Onnx) : (Onnx, Gguf);
        Install(other, 256);

        Assert.False(_operations.IsVerified(session));
        Assert.Equal(BytesIn(other.ModelPath), _operations.DiskSizeBytes(session));

        await _operations.DeleteAsync(session, default);
        AssertNothingLeft();
    }

    [Fact]
    public async Task DeletingAnotherModelLeavesBothNanoFormats()
    {
        Install(Onnx, 64);
        Install(Gguf, 512);
        var other = TranscriptionModelCatalog.GetRequired("whisper-tiny-en");
        Install(other, 32);

        await _operations.DeleteAsync(other, default);

        Assert.False(Directory.Exists(other.ModelPath));
        Assert.True(TranscriptionModelReadiness.IsVerified(Onnx));
        Assert.True(TranscriptionModelReadiness.IsVerified(Gguf));
    }

    [Fact]
    public async Task StagingThatFinishesAfterTheDeletionWasAskedForLeavesNothing()
    {
        Install(Onnx, 64);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staging = NanoStaging.Start(stop => NanoModelPack.StageAsync(Gguf, _profile.Path, async token =>
        {
            using var registration = token.Register(() => asked.TrySetResult());
            started.SetResult();
            await finish.Task;
            // Too late to be cancelled: the files are in place anyway.
            Install(Gguf, 512);
        }, stop), default);
        await started.Task.WaitAsync(Patience);

        var deletion = _operations.DeleteAsync(Onnx, default);
        await asked.Task.WaitAsync(Patience);
        Assert.False(deletion.IsCompleted);
        finish.SetResult();
        await deletion.WaitAsync(Patience);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staging);
        AssertNothingLeft();
        Assert.False(File.Exists(NanoModelPack.Preference(_profile.Path)));
        Assert.False(NextLaunchPreparesGgufAgain());
    }

    [Fact]
    public async Task StagingStillWaitingForTheSetupLockIsStoppedByTheDeletion()
    {
        Install(Onnx, 64);
        LeavePartialDownload(Gguf, 200);
        var held = await HoldSetupLock();
        try
        {
            var staging = NanoStaging.Start(async stop =>
            {
                using var client = new NativeOfflineAsrClient(Gguf);
                await client.PrepareModelAsync(cancellationToken: stop);
            }, default);

            var deletion = _operations.DeleteAsync(Onnx, default);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staging.WaitAsync(Patience));
            Assert.False(deletion.IsCompleted);

            held.Dispose();
            await deletion.WaitAsync(Patience);
        }
        finally
        {
            held.Dispose();
        }

        AssertNothingLeft();
    }

    [Fact]
    public async Task StagingInAnotherProcessDoesNotStartOnceTheOnnxFilesAreGone()
    {
        Install(Onnx, 64);
        Task staging;
        using var client = new NativeOfflineAsrClient(Gguf) { StillWanted = () => TranscriptionModelReadiness.IsVerified(Onnx) };
        using (await HoldSetupLock())
        {
            // No cancellation reaches it, as from another process.
            staging = client.PrepareModelAsync();
            NanoModelPack.DeleteFiles(Gguf);
            Assert.False(staging.IsCompleted);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => staging.WaitAsync(Patience));
        AssertNothingLeft();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileInUseFailsWithWhatIsLeftAndCanBeRetried(bool ggufInUse)
    {
        Install(Onnx, 64);
        Install(Gguf, 512);
        var pack = ggufInUse ? Gguf : Onnx;
        var inUse = Path.Combine(pack.ModelPath, pack.RequiredFiles[0]);
        using var lifecycle = new TranscriptionModelLifecycleService();

        using (new FileStream(inUse, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => lifecycle.DeleteAsync(NanoId));

            var failed = lifecycle.Snapshot(NanoId);
            Assert.Equal(TranscriptionModelStatus.DeletionFailed, failed.Status);
            Assert.Equal(new FileInfo(inUse).Length, failed.DiskSizeBytes);
            Assert.Equal((true, true), (failed.CanRetry, failed.CanDelete));
            Assert.Contains("try again", failed.StatusText);
            // What is left is not an install, so a restart now does not prepare the GGUF again.
            Assert.False(TranscriptionModelReadiness.IsVerified(Onnx));
            Assert.False(TranscriptionModelReadiness.IsVerified(Gguf));
            Assert.False(NextLaunchPreparesGgufAgain());
        }

        await lifecycle.RetryAsync(NanoId);

        AssertNothingLeft();
        var deleted = lifecycle.Snapshot(NanoId);
        Assert.Equal(0, deleted.DiskSizeBytes);
        Assert.NotEqual(TranscriptionModelStatus.DeletionFailed, deleted.Status);
    }

    [Fact]
    public async Task LinkedFoldersAreUnlinkedWithoutCountingOrDeletingWhatTheyPointTo()
    {
        using var outside = new TestDirectory();
        var linkedPack = Directory.CreateDirectory(outside.File("pack")).FullName;
        var linkedInside = Directory.CreateDirectory(outside.File("inside")).FullName;
        var stamp = Path.Combine(linkedPack, NativeOfflineAsrClient.VerificationStampName);
        File.WriteAllText(stamp, "someone else's");
        File.WriteAllText(Path.Combine(linkedInside, "file"), "someone else's");
        Install(Onnx, 64);
        var own = _operations.DiskSizeBytes(Onnx);
        ManagedLibraryTests.Junction(Gguf.ModelPath, linkedPack);
        ManagedLibraryTests.Junction(Path.Combine(Onnx.ModelPath, "linked"), linkedInside);

        Assert.Equal(own, _operations.DiskSizeBytes(Onnx));
        await _operations.DeleteAsync(Onnx, default);

        AssertNothingLeft();
        Assert.Equal("someone else's", File.ReadAllText(stamp));
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(linkedInside, "file")));
    }
}
