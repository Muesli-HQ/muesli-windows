using System.Security.Cryptography;
using System.Text;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Services.Chat;

public enum MeetingChatPassageKind
{
    Transcript,
    ManualNotes,
    GeneratedNotes
}

/// <summary>
/// One citable piece of a meeting: a transcript line or a paragraph of notes.
/// <paramref name="Index"/> is the position within its kind. For a transcript it is the index of
/// the line as <see cref="TranscriptChatMessage.Parse"/> returns it, which is also the index of the
/// bubble the meeting page draws, so a citation can scroll to it.
/// </summary>
public sealed record MeetingChatPassage(
    string Key,
    string MeetingId,
    MeetingChatPassageKind Kind,
    int Index,
    string? Timestamp,
    string? Speaker,
    string Text);

/// <summary>
/// What chat reads of one meeting, as the user sees it: the displayed transcript with speaker names
/// applied, and both kinds of notes. <see cref="Revision"/> changes whenever any of that changes.
/// </summary>
public sealed record MeetingChatDocument(
    string MeetingId,
    string Title,
    DateTimeOffset StartedAtUtc,
    string Transcript,
    string ManualNotes,
    string GeneratedNotes,
    string Revision)
{
    /// <summary>Notes paragraphs longer than this are split so one citation stays readable.</summary>
    public const int MaxNotePassageLength = 1500;

    /// <summary>
    /// Null for a meeting chat must not read: one that is still being recorded or finalized, whose
    /// text is not the saved meeting yet.
    /// </summary>
    public static MeetingChatDocument? From(MeetingDetail? detail)
    {
        if (detail is null || !IsSaved(detail.Meeting.SessionState))
        {
            return null;
        }

        var aliases = detail.SpeakerAliases
            .Where(alias => !string.IsNullOrWhiteSpace(alias.SpeakerKey))
            .GroupBy(alias => alias.SpeakerKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Alias, StringComparer.Ordinal);
        var transcript = SpeakerAliasService.Apply(
            detail.Transcript(MeetingTranscriptKind.Edited) ?? detail.Transcript(MeetingTranscriptKind.Raw) ?? "",
            aliases);
        var manual = detail.Note(MeetingNoteKind.Manual) ?? "";
        var generated = UsableGeneratedNotes(detail.Note(MeetingNoteKind.Generated) ?? "");
        return new MeetingChatDocument(
            detail.Meeting.Id,
            detail.Meeting.Title,
            detail.Meeting.CreatedAtUtc,
            transcript,
            manual,
            generated,
            ComputeRevision(detail.Meeting.Title, detail.Meeting.CreatedAtUtc, transcript, manual, generated));
    }

    public bool HasContent =>
        !string.IsNullOrWhiteSpace(Transcript) ||
        !string.IsNullOrWhiteSpace(ManualNotes) ||
        !string.IsNullOrWhiteSpace(GeneratedNotes);

    /// <summary>
    /// Every passage in a fixed order: transcript lines, then the user's notes, then generated
    /// notes. Keys are S1, S2 and so on in that order, so the same revision always yields the same
    /// keys.
    /// </summary>
    public IReadOnlyList<MeetingChatPassage> Passages()
    {
        var passages = new List<MeetingChatPassage>();
        var lines = TranscriptChatMessage.Parse(Transcript);
        for (var index = 0; index < lines.Length; index++)
        {
            passages.Add(new MeetingChatPassage(
                Key(passages.Count),
                MeetingId,
                MeetingChatPassageKind.Transcript,
                index,
                lines[index].Timestamp,
                lines[index].Speaker,
                lines[index].Text));
        }

        AddNotes(passages, ManualNotes, MeetingChatPassageKind.ManualNotes);
        AddNotes(passages, GeneratedNotes, MeetingChatPassageKind.GeneratedNotes);
        return passages;
    }

    private void AddNotes(List<MeetingChatPassage> passages, string notes, MeetingChatPassageKind kind)
    {
        var index = 0;
        foreach (var paragraph in NoteParagraphs(notes))
        {
            passages.Add(new MeetingChatPassage(Key(passages.Count), MeetingId, kind, index++, null, null, paragraph));
        }
    }

    private static string Key(int position) => $"S{position + 1}";

    /// <summary>
    /// Paragraphs are blocks separated by blank lines. A heading on its own says nothing citable, so
    /// it is kept with the block that follows it.
    /// </summary>
    internal static IEnumerable<string> NoteParagraphs(string notes)
    {
        var pendingHeading = "";
        foreach (var block in notes.Replace("\r\n", "\n").Replace('\r', '\n')
                     .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var text = pendingHeading.Length > 0 ? $"{pendingHeading}\n{block}" : block;
            if (!block.Contains('\n') && block.StartsWith('#'))
            {
                pendingHeading = text;
                continue;
            }

            pendingHeading = "";
            for (var start = 0; start < text.Length; start += MaxNotePassageLength)
            {
                yield return text.Substring(start, Math.Min(MaxNotePassageLength, text.Length - start)).Trim();
            }
        }
    }

    private static bool IsSaved(MeetingSessionState state) => state is
        MeetingSessionState.Completed or
        MeetingSessionState.Failed or
        MeetingSessionState.Cancelled or
        MeetingSessionState.RecoverableInterruption or
        MeetingSessionState.NoteOnly;

    /// <summary>Notes that only report a failed generation are not evidence about the meeting.</summary>
    private static string UsableGeneratedNotes(string notes)
    {
        var trimmed = notes.TrimStart();
        return trimmed.StartsWith("## Summary failed", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("## Raw Transcript", StringComparison.OrdinalIgnoreCase)
            ? ""
            : notes;
    }

    private static string ComputeRevision(
        string title, DateTimeOffset startedAtUtc, string transcript, string manualNotes, string generatedNotes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { title, startedAtUtc.UtcTicks.ToString(), transcript, manualNotes, generatedNotes })
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            // Length-prefixed so moving text from the end of one field to the start of the next
            // cannot produce the same hash.
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
