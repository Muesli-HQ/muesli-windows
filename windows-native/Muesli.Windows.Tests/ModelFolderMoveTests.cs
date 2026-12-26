namespace Muesli.Windows.Tests;

public sealed class ModelFolderMoveTests
{
    [Fact]
    public async Task A_folder_with_a_file_open_for_a_moment_is_still_moved()
    {
        using var directory = new TestDirectory();
        var (source, destination, file) = Model(directory);
        var scan = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Throws<UnauthorizedAccessException>(() => RenameNow(source, destination));

        var move = ModelFolderMove.MoveAsync(source, destination, CancellationToken.None);
        await Task.Delay(300);
        Assert.False(move.IsCompleted);
        await scan.DisposeAsync();
        await move;

        Assert.True(File.Exists(Path.Combine(destination, "onnx", "model.onnx")));
        Assert.False(Directory.Exists(source));
    }

    [Fact]
    public async Task A_folder_that_stays_in_use_is_kept_and_the_reason_is_plain()
    {
        using var directory = new TestDirectory();
        var (source, destination, file) = Model(directory);
        await using var held = File.OpenRead(file);

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            ModelFolderMove.MoveAsync(source, destination, CancellationToken.None, TimeSpan.FromMilliseconds(200)));

        Assert.StartsWith("Another program", failure.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(file));
        using var cancelled = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModelFolderMove.MoveAsync(source, destination, cancelled.Token));
    }

    [Fact]
    public async Task A_missing_folder_fails_at_once()
    {
        using var directory = new TestDirectory();

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            ModelFolderMove.MoveAsync(directory.File("missing"), directory.File("model"), CancellationToken.None));
    }

    private static void RenameNow(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException exception) when (exception.HResult == unchecked((int)0x80070005))
        {
            // .NET reports the refused rename as either type.
            throw new UnauthorizedAccessException(exception.Message, exception);
        }
    }

    private static (string Source, string Destination, string File) Model(TestDirectory directory)
    {
        var source = directory.File(".model.resume");
        Directory.CreateDirectory(Path.Combine(source, "onnx"));
        var file = Path.Combine(source, "onnx", "model.onnx");
        File.WriteAllText(file, "weights");
        return (source, directory.File("model"), file);
    }
}
