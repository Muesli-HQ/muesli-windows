namespace Muesli.Windows.Services;

public sealed class DictationFailedException(
    string reason,
    FailedDictation? recovery,
    string? keptRecordingPath,
    Exception inner) : Exception(reason, inner)
{
    public string Reason { get; } = reason;
    public FailedDictation? Recovery { get; } = recovery;
    public string? KeptRecordingPath { get; } = keptRecordingPath;
    public bool RecordingIsSaved => Recovery is not null || KeptRecordingPath is not null;
    public bool NeedsRestart => InnerException is GpuDeviceLostException;
}

public sealed class CaptureFinalizationException(IReadOnlyList<string> partPaths, Exception inner)
    : Exception("The recording could not be finished.", inner)
{
    public IReadOnlyList<string> PartPaths { get; } = partPaths;
}

public static class DictationFailureText
{
    public const string RecordingSaved = "Your recording is saved.";
    public const string LiveTranscriptionIncomplete = "Live transcription could not finish.";
    public const string DiskFull = "The disk is full, so muesli could not save the recording.";
    public const string CouldNotFinishRecording = "muesli could not finish this recording.";
    public const string Interrupted = "muesli closed before this recording was transcribed.";
    private const int DiskFullCode = unchecked((int)0x80070070);
    private const int HandleDiskFullCode = unchecked((int)0x80070027);

    public static bool IsDiskFull(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is IOException && current.HResult is DiskFullCode or HandleDiskFullCode) return true;
        }

        return false;
    }

    public static string Reason(Exception exception, string modelName) => exception switch
    {
        DictationFailedException failed => failed.Reason,
        GpuDeviceLostException or DictationRecoveryException or DictationCaptureException or HostedDictationException => exception.Message,
        BufferedDictationFinalizer.IncompleteStream => LiveTranscriptionIncomplete,
        _ when IsDiskFull(exception) => DiskFull,
        CaptureFinalizationException => CouldNotFinishRecording,
        OutOfMemoryException => $"There was not enough memory to run {modelName}.",
        InvalidOperationException { InnerException: null } and not ObjectDisposedException => exception.Message,
        _ => $"{modelName} could not transcribe this recording."
    };

    public static string PillStatus(DictationFailedException failure) =>
        failure.NeedsRestart ? "Dictation failed: graphics driver reset. Restart muesli."
        : failure.RecordingIsSaved ? $"Dictation failed. {RecordingSaved}"
        : $"Dictation failed. {failure.Reason}";
}

public static class DictationFailurePolicy
{
    public static bool ShouldPreserve(Exception failure, bool cancellationRequested, bool isTemporaryCapture) =>
        !isTemporaryCapture && HostedDictationFallbackPolicy.ShouldFallback(failure, cancellationRequested);

    public static DictationFailedException Preserve(
        Exception failure,
        DictationRecoveryStore? store,
        string wavPath,
        DateTimeOffset startedAt,
        double durationSeconds,
        string modelName,
        Action<string, Exception> report)
    {
        var reason = DictationFailureText.Reason(failure, modelName);
        if (store is null) return new DictationFailedException(reason, null, null, failure);
        var partial = (failure as BufferedDictationFinalizer.IncompleteStream)?.PartialText;
        try
        {
            var record = store.Save(
                wavPath, startedAt, durationSeconds, modelName, reason, string.IsNullOrWhiteSpace(partial) ? null : partial);
            return new DictationFailedException(reason, record, null, failure);
        }
        catch (DictationRecoveryException empty)
        {
            report("The failed dictation had no recording to keep.", empty);
            return new DictationFailedException(reason, null, null, failure);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            report("The failed dictation could not be added to the recordings to recover; keeping the original file.", exception);
            return new DictationFailedException(reason, null, KeepOriginal(wavPath, report), failure);
        }
    }

    private static string? KeepOriginal(string wavPath, Action<string, Exception> report)
    {
        var kept = Path.Combine(Path.GetDirectoryName(wavPath)!, $"failed-dictation-{Guid.NewGuid():N}.wav");
        try
        {
            File.Move(wavPath, kept);
            return kept;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            report("The failed dictation's original recording could not be kept.", exception);
            return null;
        }
    }
}
