using System.Runtime.InteropServices;

namespace Muesli.Windows.Services;

public sealed record MeetingImportItem(string Path, int Number, int Total)
{
    public string FileName => System.IO.Path.GetFileName(Path);

    public string Title => System.IO.Path.GetFileNameWithoutExtension(Path) is { Length: > 0 } name
        ? name
        : "Imported Recording";

    public string ProgressLabel(string stage) => Total > 1 ? $"{Number} of {Total} · {stage}" : stage;

    public double OverallPercent(double filePercent) =>
        (Number - 1 + Math.Clamp(filePercent, 0, 100) / 100) / Total * 100;
}

public sealed record MeetingImportFailure(string FileName, string Message);

public sealed class MeetingImportBatch
{
    public const int NamedFailureLimit = 5;
    private const int MissingStream = unchecked((int)0xC00D36B3);

    private readonly List<string> _meetingIds = [];
    private readonly List<MeetingImportFailure> _failures = [];

    private MeetingImportBatch()
    {
    }

    public IReadOnlyList<string> MeetingIds => _meetingIds;

    public IReadOnlyList<MeetingImportFailure> Failures => _failures;

    public bool WasCancelled { get; private set; }

    public string? FailureMessage
    {
        get
        {
            if (_failures.Count == 0) return null;
            var total = _meetingIds.Count + _failures.Count;
            if (total == 1) return _failures[0].Message;
            var lines = new List<string> { $"Imported {_meetingIds.Count} of {total} files." };
            lines.AddRange(_failures.Take(NamedFailureLimit).Select(failure => $"{failure.FileName}: {failure.Message}"));
            if (_failures.Count > NamedFailureLimit) lines.Add($"And {_failures.Count - NamedFailureLimit} more.");
            return string.Join("\n", lines);
        }
    }

    private static string Describe(Exception exception) => exception switch
    {
        COMException { HResult: MissingStream } => "No audio track found.",
        COMException or FormatException or EndOfStreamException => "This file cannot be read.",
        _ => exception.Message
    };

    public static async Task<MeetingImportBatch> RunAsync(
        IReadOnlyList<string> paths,
        Func<MeetingImportItem, CancellationToken, Task<string>> importFile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(importFile);
        var batch = new MeetingImportBatch();
        for (var index = 0; index < paths.Count && !cancellationToken.IsCancellationRequested; index++)
        {
            var item = new MeetingImportItem(paths[index], index + 1, paths.Count);
            try
            {
                batch._meetingIds.Add(await importFile(item, cancellationToken));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                batch._failures.Add(new MeetingImportFailure(item.FileName, Describe(exception)));
            }
            catch (Exception)
            {
                break;
            }
        }
        batch.WasCancelled = cancellationToken.IsCancellationRequested;
        return batch;
    }
}
