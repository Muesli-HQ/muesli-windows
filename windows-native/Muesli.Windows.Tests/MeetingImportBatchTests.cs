using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingImportBatchTests
{
    [Theory]
    [InlineData("empty.wav", 0)]
    [InlineData("empty.mp3", 0)]
    [InlineData("empty.mp4", 0)]
    [InlineData("damaged.wav", 4000)]
    [InlineData("damaged.mp4", 4000)]
    public async Task AFileWindowsCannotOpenSaysSoInPlainWords(string name, int length)
    {
        using var directory = new TestDirectory();
        var path = directory.File(name);
        var bytes = new byte[length];
        new Random(7).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);

        var batch = await MeetingImportBatch.RunAsync([path], (item, _) =>
        {
            ResampledAudio.ReadMono16k(item.Path, out var _);
            return Task.FromResult("never");
        });

        Assert.Equal("This file cannot be read.", batch.FailureMessage);
    }

    [Fact]
    public async Task AVideoWithoutSoundSaysThatNoAudioWasFound()
    {
        var batch = await MeetingImportBatch.RunAsync(["silent.mp4"], (_, _) =>
            throw new System.Runtime.InteropServices.COMException("The stream number provided was invalid.", unchecked((int)0xC00D36B3)));

        Assert.Equal("No audio track found.", batch.FailureMessage);
    }

    private static readonly string[] Files = [@"C:\meetings\Review.m4a", @"C:\meetings\Lunch call.MP3", @"C:\meetings\Planning.wav"];

    [Fact]
    public async Task One_import_finishes_before_the_next_starts_in_selection_order()
    {
        var events = new List<string>();
        var batch = await MeetingImportBatch.RunAsync(Files, async (item, _) =>
        {
            events.Add(item.ProgressLabel(item.Title));
            await Task.Yield();
            events.Add("Saved");
            return $"meeting-{item.Number}";
        });

        Assert.Equal(["1 of 3 · Review", "Saved", "2 of 3 · Lunch call", "Saved", "3 of 3 · Planning", "Saved"], events);
        Assert.Equal(["meeting-1", "meeting-2", "meeting-3"], batch.MeetingIds);
        Assert.Null(batch.FailureMessage);
        Assert.False(batch.WasCancelled);
    }

    [Fact]
    public async Task A_failed_recording_is_named_without_losing_the_other_meetings()
    {
        var batch = await MeetingImportBatch.RunAsync(Files, (item, _) =>
            item.Number == 2 ? throw new InvalidOperationException("No audio") : Task.FromResult($"meeting-{item.Number}"));

        Assert.Equal(["meeting-1", "meeting-3"], batch.MeetingIds);
        Assert.Equal("Imported 2 of 3 files.\nLunch call.MP3: No audio", batch.FailureMessage);
    }

    [Fact]
    public async Task A_large_failed_batch_reports_the_total_and_names_only_five_files()
    {
        var files = Enumerable.Range(1, 8).Select(number => $@"C:\recording-{number}.wav").ToList();
        var batch = await MeetingImportBatch.RunAsync(files, (_, _) => throw new InvalidOperationException("No audio"));

        Assert.StartsWith("Imported 0 of 8 files.", batch.FailureMessage);
        Assert.Contains("recording-5.wav", batch.FailureMessage);
        Assert.DoesNotContain("recording-6.wav", batch.FailureMessage);
        Assert.EndsWith("And 3 more.", batch.FailureMessage);
    }

    [Fact]
    public async Task Cancelling_during_a_file_keeps_finished_meetings_and_skips_the_rest()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new List<int>();
        var batch = await MeetingImportBatch.RunAsync(Files, (item, token) =>
        {
            started.Add(item.Number);
            if (item.Number == 2) cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult($"meeting-{item.Number}");
        }, cancellation.Token);

        Assert.Equal([1, 2], started);
        Assert.Equal(["meeting-1"], batch.MeetingIds);
        Assert.Null(batch.FailureMessage);
        Assert.True(batch.WasCancelled);
    }

    [Fact]
    public async Task Cancelling_stops_the_queue_when_the_file_in_progress_still_finishes()
    {
        using var cancellation = new CancellationTokenSource();
        var batch = await MeetingImportBatch.RunAsync(Files, (item, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult($"meeting-{item.Number}");
        }, cancellation.Token);

        Assert.Equal(["meeting-1"], batch.MeetingIds);
        Assert.True(batch.WasCancelled);
    }

    [Fact]
    public async Task A_provider_timeout_fails_one_file_and_does_not_stop_the_queue()
    {
        var batch = await MeetingImportBatch.RunAsync(Files, (item, _) =>
            item.Number == 1 ? throw new TaskCanceledException("The request timed out.") : Task.FromResult($"meeting-{item.Number}"));

        Assert.Equal(["meeting-2", "meeting-3"], batch.MeetingIds);
        Assert.Equal("The request timed out.", Assert.Single(batch.Failures).Message);
    }

    [Fact]
    public async Task A_single_import_keeps_its_plain_progress_and_error_wording()
    {
        var batch = await MeetingImportBatch.RunAsync([Files[0]], (item, _) =>
        {
            Assert.Equal("Transcribing", item.ProgressLabel("Transcribing"));
            throw new InvalidOperationException("No audio");
        });

        Assert.Equal("No audio", batch.FailureMessage);
    }

    [Fact]
    public void Overall_progress_only_moves_forward_across_files()
    {
        Assert.Equal(0, new MeetingImportItem(Files[0], 1, 4).OverallPercent(0));
        Assert.Equal(25, new MeetingImportItem(Files[0], 1, 4).OverallPercent(100));
        Assert.Equal(37.5, new MeetingImportItem(Files[1], 2, 4).OverallPercent(50));
        Assert.Equal(100, new MeetingImportItem(Files[2], 4, 4).OverallPercent(250));
    }
}
