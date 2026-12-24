using Muesli.Windows.Core.Profiles;

namespace Muesli.Windows.Services;

public sealed class DictationRecordings(IMuesliProfilePaths profile, Action<string, Exception> report)
{
    private const string LatestCopy = "last-dictation.wav";
    private const string RescuedOriginals = "failed-dictation-*.wav";

    public DictationAudioArchive Kept { get; } =
        new(Path.Combine(profile.RootDirectory, DictationAudioArchive.DirectoryName));

    public DictationRecoveryStore Failed { get; } =
        new(Path.Combine(profile.RootDirectory, DictationRecoveryStore.DirectoryName));

    public bool Discard(string dictationId) => DiscardEach(
    [
        () => Kept.Discard(dictationId),
        .. FailuresSavedAs(dictationId).Select(id => (Action)(() => Failed.Discard(id))),
        DeleteLatestCopy
    ]);

    public bool DiscardAll() => DiscardEach(
    [
        Failed.DiscardAll,
        .. Kept.Files().Concat(RescuedCaptures()).Select(path => (Action)(() => File.Delete(path))),
        DeleteLatestCopy
    ]);

    public bool DiscardLatestCopy() => DiscardEach([DeleteLatestCopy]);

    private void DeleteLatestCopy() => File.Delete(Path.Combine(profile.CaptureDirectory, LatestCopy));

    private IEnumerable<Guid> FailuresSavedAs(string dictationId)
    {
        try { return Failed.Recordings().Where(record => record.HistoryId == dictationId).Select(record => record.Id).ToList(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            report("The recordings to recover could not be checked for a deleted dictation.", exception);
            return [];
        }
    }

    private IEnumerable<string> RescuedCaptures() => Directory.Exists(profile.CaptureDirectory)
        ? Directory.GetFiles(profile.CaptureDirectory, RescuedOriginals)
        : [];

    private bool DiscardEach(IEnumerable<Action> removals)
    {
        var removedAll = true;
        foreach (var remove in removals)
        {
            try { remove(); }
            catch (DirectoryNotFoundException) { }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DictationRecoveryException)
            {
                removedAll = false;
                report("A deleted dictation's recording could not be removed.", exception);
            }
        }

        return removedAll;
    }
}
