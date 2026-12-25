namespace Muesli.Windows.Services;

internal static class UnfinishedDictation
{
    public static DictationFailedException Keep(
        CaptureFinalizationException failure,
        DictationRecoveryStore? store,
        string modelName,
        Action<string, Exception> report)
    {
        var kept = new List<DictationFailedException>();
        foreach (var part in failure.PartPaths)
        {
            kept.Add(DictationFailurePolicy.Preserve(
                failure,
                store,
                part,
                new DateTimeOffset(File.GetCreationTime(part)),
                DictationRecoveryStore.DurationSeconds(part),
                modelName,
                report));
            CapturedAudio.TryDelete(part);
        }

        return kept.Find(part => part.RecordingIsSaved) ?? kept[0];
    }
}
