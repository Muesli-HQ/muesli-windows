using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Services.Library;

/// <summary>
/// Read access to the library for consumers that only look: meeting chat today, and a command-line
/// tool for coding agents. It has no method that writes, so handing one to code that builds prompts
/// from model output cannot change the library.
/// </summary>
public interface ILibraryReader
{
    /// <summary>A meeting with its transcripts, notes and speaker names, or null when it does not exist.</summary>
    MeetingDetail? FindMeeting(string id);
}

public sealed class LibraryReader : ILibraryReader
{
    private readonly MuesliPersistenceStore _store;

    private LibraryReader(MuesliPersistenceStore store) => _store = store;

    /// <summary>Reads through a store the caller already has open, as the app does.</summary>
    public static LibraryReader Over(MuesliPersistenceStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new LibraryReader(store);
    }

    public MeetingDetail? FindMeeting(string id) =>
        string.IsNullOrWhiteSpace(id) ? null : _store.Meetings.FindDetail(id);
}
