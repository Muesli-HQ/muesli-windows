using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Cotypist;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.Tests;

public sealed class HistoryScopeTests
{
    private static readonly DateTime Now = new(2026, 10, 14, 15, 0, 0, DateTimeKind.Local);
    private static readonly DictationTargetApp Notepad = new("Notepad", "notepad.exe", null);

    [Fact]
    public void AScopeLimitsByDateAndAppAcrossTimeZones()
    {
        (DateTime At, DictationTargetApp? App)[] rows =
        [
            (Now.AddHours(-1).ToUniversalTime(), Notepad),
            (Now.AddDays(-1), null),
            (Now.AddDays(-5), Notepad with { Name = "Old name", AppId = "NOTEPAD.EXE" })
        ];

        Assert.Equal(3, Count(new HistoryScope()));
        Assert.Equal(2, Count(new HistoryScope(DateIndex: 1)));
        Assert.Equal(2, Count(new HistoryScope(App: Notepad)));
        Assert.Equal(1, Count(new HistoryScope(1, Notepad)));

        int Count(HistoryScope scope) => scope.Apply(rows, row => row.At, row => row.App, Now).Count();
    }

    [Fact]
    public void AnEmptyScopeNamesTheFilteredApp()
    {
        Assert.Equal("No dictations yet", new HistoryScope().EmptyTitle("dictations"));
        Assert.Equal("No activity for Notepad", new HistoryScope(App: Notepad).EmptyTitle("activity"));
        Assert.Equal(("Last week", "All apps"), (new HistoryScope(2).DateLabel, new HistoryScope(2).AppLabel));
    }

    [Fact]
    public void AutoTypeSessionsAppearWithTheirSentencesAndCanBeRemoved()
    {
        using var directory = new TestDirectory();
        var paths = MuesliProfilePaths.Isolated(directory.Path);
        Directory.CreateDirectory(paths.DataDirectory);
        Assert.True(new PersistenceCutover(paths.DataDirectory).EnsureMigrated().Succeeded);

        using var library = new WinUiLibraryContext(paths);
        var history = new CotypistHistoryStore(((SqliteLibraryHistoryAdapter)library.History).Store.Database);
        foreach (var word in new[] { "one", "two", "three", "four" })
        {
            history.Record(new CotypistSuggestionEvent(
                new DateTimeOffset(Now), "notepad.exe", "Notepad", "pause", word, word, CotypistOutcome.Accepted, null, null, null, "", "", "Write "));
        }

        var entry = Assert.Single(library.ReadAutoTypeEntries());
        Assert.True(entry is { IsAutoType: true, IsMeeting: false, KindLabel: "AutoType", HiddenAutoTypeLabel: "+1 more" });
        Assert.Equal(["one", "two", "three"], entry.AutoTypeSentences.Select(sentence => sentence.Text));
        Assert.StartsWith("Write one", entry.Title, StringComparison.Ordinal);
        Assert.True(DictationTargetApps.Same(Notepad, entry.TargetApp));

        library.DeleteAutoTypeSession(entry.AutoType!.Id);
        Assert.Empty(library.ReadAutoTypeEntries());
    }
}
