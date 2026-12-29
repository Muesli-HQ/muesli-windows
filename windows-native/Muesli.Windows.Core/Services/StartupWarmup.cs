using Microsoft.Data.Sqlite;

namespace Muesli.Windows.Services;

/// <summary>
/// Prepares, on background threads, the one-time runtime state that launch is about to need: the
/// JSON type information for settings, SQLite's native library, and the log redaction patterns.
/// The UI thread is busy loading XAML at that moment and would otherwise build each of them in turn
/// before the dashboard appears.
/// <para>
/// This is only a head start. It reads and writes no file, and nothing waits for it or depends on
/// it: the launch path does the same work itself, in the same order, and reports any failure there.
/// </para>
/// </summary>
public static class StartupWarmup
{
    public static Task Begin() => Task.WhenAll(
        Task.Run(static () => Try(AtomicJsonFile.Warm<MuesliSettings>)),
        Task.Run(static () => Try(WarmDatabaseEngine)),
        Task.Run(static () => Try(static () => AppLogService.Redact("startup"))));

    private static void WarmDatabaseEngine()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        using var reader = command.ExecuteReader();
        reader.Read();
    }

    private static void Try(Action warm)
    {
        try { warm(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The launch path meets the same failure and handles it where the user can be told.
        }
    }
}
