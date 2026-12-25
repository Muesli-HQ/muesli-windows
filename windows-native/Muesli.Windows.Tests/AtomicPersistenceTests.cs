namespace Muesli.Windows.Tests;

public sealed class AtomicPersistenceTests
{
    [Fact]
    public void LoadsLegacyVersionZeroArray()
    {
        using var directory = new TestDirectory();
        var path = directory.File("history.json");
        File.WriteAllText(path, "[\"one\",\"two\"]");

        var result = new AtomicJsonFile().Load(path, new List<string>());

        Assert.Equal(["one", "two"], result.Value);
        Assert.False(result.HadCorruption);
    }

    [Fact]
    public void AtomicSaveCreatesEnvelopeAndRecoverableBackup()
    {
        using var directory = new TestDirectory();
        var path = directory.File("history.json");
        var store = new AtomicJsonFile();
        store.Save(path, new[] { "first" });
        store.Save(path, new[] { "second" });
        File.WriteAllText(path, "{not json");

        var recovered = store.Load(path, Array.Empty<string>());

        Assert.True(recovered.RecoveredFromBackup);
        Assert.Equal(["first"], recovered.Value);
        Assert.Contains(Directory.EnumerateFiles(directory.Path), file => file.Contains(".corrupt-", StringComparison.Ordinal));
        Assert.Equal(["first"], store.Load(path, Array.Empty<string>()).Value);
    }

    [Fact]
    public void MalformedJsonIsQuarantinedInsteadOfTreatedAsNormalEmptyHistory()
    {
        using var directory = new TestDirectory();
        var path = directory.File("history.json");
        File.WriteAllText(path, "nope");

        var result = new AtomicJsonFile().Load(path, new[] { "fallback" });

        Assert.True(result.HadCorruption);
        Assert.False(result.RecoveredFromBackup);
        Assert.Equal(["fallback"], result.Value);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.EnumerateFiles(directory.Path));
    }

    [Fact]
    public async Task ConcurrentSavesNeverInterleaveJson()
    {
        using var directory = new TestDirectory();
        var path = directory.File("concurrent.json");
        var store = new AtomicJsonFile();

        await Task.WhenAll(Enumerable.Range(0, 24).Select(value => Task.Run(() => store.Save(path, new[] { value }))));

        var loaded = store.Load(path, Array.Empty<int>()).Value;
        Assert.Single(loaded);
        Assert.InRange(loaded[0], 0, 23);
    }

    [Fact]
    public void FailedReplaceLeavesPreviousDestinationReadable()
    {
        using var directory = new TestDirectory();
        var path = directory.File("safe.json");
        new AtomicJsonFile().Save(path, new[] { "safe" });
        var failing = new AtomicJsonFile(beforeReplace: _ => throw new IOException("simulated"));

        Assert.Throws<IOException>(() => failing.Save(path, new[] { "lost" }));
        Assert.Equal(["safe"], new AtomicJsonFile().Load(path, Array.Empty<string>()).Value);
    }

    [Fact]
    public void SavingWaitsForAProgramThatHoldsTheFileForAMoment()
    {
        using var directory = new TestDirectory();
        var path = directory.File("held.json");
        new AtomicJsonFile().Save(path, new[] { "old" });
        var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var release = new Thread(() =>
        {
            Thread.Sleep(40);
            reader.Dispose();
        });
        release.Start();

        try { new AtomicJsonFile().Save(path, new[] { "new" }); }
        finally { release.Join(); }

        Assert.Equal(["new"], new AtomicJsonFile().Load(path, Array.Empty<string>()).Value);
    }

    [Fact]
    public async Task TransientReadLockIsRetriedWithoutQuarantiningValidJson()
    {
        using var directory = new TestDirectory();
        var path = directory.File("locked.json");
        new AtomicJsonFile().Save(path, new[] { "valid" });
        using var exclusiveStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        // Use a dedicated thread: the full suite deliberately creates thread-pool pressure, and a
        // delayed pool continuation can otherwise keep this synthetic 40 ms lock alive beyond the
        // production retry window and turn the test into a scheduler lottery.
        var release = Task.Factory.StartNew(
            () =>
            {
                Thread.Sleep(40);
                exclusiveStream.Dispose();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        AtomicJsonLoadResult<string[]> result;
        try
        {
            result = new AtomicJsonFile().Load(path, Array.Empty<string>());
        }
        finally
        {
            // Always close the lock and join its releasing task before the temporary directory is
            // torn down. This keeps a failed assertion or retry exhaustion from leaking the handle
            // into TestDirectory.Dispose on slower Windows CI workers.
            exclusiveStream.Dispose();
            await release;
        }

        Assert.Equal(["valid"], result.Value);
        Assert.False(result.HadCorruption);
        Assert.DoesNotContain(
            Directory.EnumerateFiles(directory.Path),
            candidate => candidate.Contains(".corrupt-", StringComparison.Ordinal));
    }

    [Fact]
    public void PersistentReadLockIsAnIoFailureAndDoesNotMoveValidJson()
    {
        using var directory = new TestDirectory();
        var path = directory.File("locked.json");
        new AtomicJsonFile().Save(path, new[] { "valid" });
        using var exclusiveStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.ThrowsAny<IOException>(() => new AtomicJsonFile().Load(path, Array.Empty<string>()));

        Assert.True(File.Exists(path));
        Assert.DoesNotContain(
            Directory.EnumerateFiles(directory.Path),
            candidate => candidate.Contains(".corrupt-", StringComparison.Ordinal));
    }

    private static void AssertSecretAbsentFromArtifacts(string directory, string fileName, string secret)
    {
        var artifacts = Directory.EnumerateFiles(directory)
            .Where(path => Path.GetFileName(path).Contains(fileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(artifacts);
        Assert.All(
            artifacts,
            artifact => Assert.DoesNotContain(secret, File.ReadAllText(artifact), StringComparison.Ordinal));
    }
}

internal sealed class TestDirectory : IDisposable
{
    private const int DeleteAttemptCount = 5;

    public TestDirectory(string prefix = "muesli-tests-")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }
    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }

                return;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException &&
                attempt < DeleteAttemptCount)
            {
                // Windows can report a just-closed file handle as busy for a short interval. Retry
                // that transient condition, but let the final failure escape so genuine resource
                // leaks remain visible to the test suite.
                Thread.Sleep(50 * attempt);
            }
        }
    }
}
