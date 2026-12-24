using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Muesli.Windows.Services.Chat;

/// <summary>
/// The kinds of saved history a general chat can look through. macOS has more (Quill, AutoType, screen
/// history, recaps, Vidshots, Computer Use inputs); Windows does not save those, so they are not offered.
/// </summary>
public enum ChatHistoryKind { Dictation, Chat, Meeting }

/// <summary>One saved record as chat sees it.</summary>
internal sealed record ChatHistoryRecord(string Id, DateTimeOffset Date, string App, string Title, string Text);

/// <summary>A source a turn read. Only its identity is stored, never its text.</summary>
internal sealed record ChatHistoryDependency(string Kind, string Id, string Parent)
{
    public static ChatHistoryDependency Dictation(string id) => new("dictation", id, id);
    public static ChatHistoryDependency Meeting(string id) => new("meeting", id, id);
    public static ChatHistoryDependency Chat(string id) => new("chat", id, id);
}

internal sealed class HistoryQueryLimitException() : Exception("History query exceeded its work limit. No partial analysis was returned.");

/// <summary>
/// macOS HistoryQueryWork: one time and row budget over the projection, the query and the dependency
/// write. Owned by one retrieval; never shared between concurrent queries.
/// </summary>
internal sealed class HistoryQueryWork(TimeSpan? time = null, int maximumRows = HistoryQueryWork.DefaultMaximumRows, CancellationToken cancellationToken = default)
{
    public const int DefaultMaximumRows = 100_000;

    private readonly long _deadline = Stopwatch.GetTimestamp() + (long)((time ?? TimeSpan.FromSeconds(10)).TotalSeconds * Stopwatch.Frequency);
    private int _rows;

    public int RemainingRows => maximumRows - _rows;

    private TimeSpan Remaining => TimeSpan.FromSeconds((_deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);

    public void Check()
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Stopwatch.GetTimestamp() >= _deadline) throw new HistoryQueryLimitException();
    }

    public void Account(int rows)
    {
        Check();
        if (rows < 0 || rows > RemainingRows) throw new HistoryQueryLimitException();
        _rows += rows;
    }

    public HistoryQueryWork LimitedTo(TimeSpan time) => new(time < Remaining ? time : Remaining, maximumRows, cancellationToken);

    /// <summary>Stops a statement that is still running when the budget ends or the answer is cancelled.</summary>
    public T WithProgress<T>(SqliteConnection connection, Func<HistoryQueryWork, T> operation)
    {
        Check();
        var handle = connection.Handle!;
        raw.sqlite3_progress_handler(handle, 1_000,
            _ => cancellationToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= _deadline ? 1 : 0, null);
        try
        {
            var result = operation(this);
            Check();
            return result;
        }
        catch (SqliteException)
        {
            Check(); // Report the cancellation or the limit rather than SQLITE_INTERRUPT.
            throw;
        }
        finally { raw.sqlite3_progress_handler(handle, 0, null, null); }
    }
}
