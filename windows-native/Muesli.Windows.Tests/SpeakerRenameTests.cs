using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class SpeakerRenameTests
{
    private const string Transcript = "[00:01] You: hi\n[00:02] Speaker 1: hello\n[00:03] Speaker 2: hey\n[00:04] Speaker 3: yo";

    private static SpeakerRename Rename(string source, Dictionary<string, string>? aliases = null,
        IReadOnlyList<MeetingParticipant>? participants = null, IReadOnlyList<MeetingPerson>? people = null) =>
        SpeakerRename.For(Transcript, aliases ?? [], source, participants ?? [], people ?? []);

    [Fact]
    public void AGenericSpeakerStartsWithAnEmptyNameAndCannotBeReverted()
    {
        var rename = Rename("Speaker 1");
        Assert.Equal(("Speaker 1", "", "Name for Speaker 1", false),
            (rename.Current, rename.InitialDraft, rename.Placeholder, rename.CanRevert));
    }

    [Fact]
    public void ARenamedSpeakerCanBeRevertedToItsStoredLabel()
    {
        var rename = Rename("Speaker 1", new() { ["Speaker 1"] = "Priya" });
        Assert.Equal(("Priya", "Priya", true, "Not Priya (revert)"),
            (rename.Current, rename.InitialDraft, rename.CanRevert, rename.RevertLabel));
    }

    [Theory]
    [InlineData("Sam", true)]
    [InlineData("  sam  lee ", true)]
    [InlineData("", false)]
    [InlineData("You", false)]
    [InlineData("jörg", false)]
    [InlineData("Speaker 3", false)]
    [InlineData("https://x.dev", false)]
    [InlineData("Summary", false)]
    [InlineData("Speaker 1", false)]
    public void NamesAreCheckedBeforeTheyCanBeApplied(string draft, bool allowed)
    {
        var rename = Rename("Speaker 1", new() { ["Speaker 2"] = "Jorg" });
        Assert.Equal(allowed, rename.CanApply(draft));
    }

    [Fact]
    public void ANameAnotherSpeakerUsesIsExplained() =>
        Assert.Equal(SpeakerRename.CollisionError, Rename("Speaker 1", new() { ["Speaker 2"] = "Sam" }).Error("sam"));

    [Fact]
    public void YourOwnMicrophoneCannotBeRenamed()
    {
        Assert.False(SpeakerRename.CanRename("You"));
        Assert.False(SpeakerRename.CanRename(null));
        Assert.True(SpeakerRename.CanRename("Speaker 1"));
    }

    [Fact]
    public void SuggestionsPutThisMeetingsPeopleFirstAndMarkNamesInUse()
    {
        var rename = Rename("Speaker 1", new() { ["Speaker 2"] = "Sam" },
            [new MeetingParticipant("1", "Priya", "priya@example.com")],
            [new MeetingPerson("a", "Priya S", ["PRIYA@example.com"], ["x"]), new MeetingPerson("b", "Sam", [], ["x"]), new MeetingPerson("c", "Alex", ["alex@example.com"], ["x"])]);
        Assert.Equal(["Priya", "Sam", "Alex"], rename.People.Select(person => person.Name));
        Assert.Equal([SpeakerSuggestionState.Available, SpeakerSuggestionState.InUse, SpeakerSuggestionState.Available],
            rename.People.Select(rename.StateOf));
        Assert.Null(rename.AddToPeopleLabel("priya"));
        Assert.Equal("Also link to this meeting", rename.AddToPeopleLabel("Alex"));
        Assert.Equal("alex@example.com", rename.EmailFor("Alex"));
        Assert.Equal("Also add to People and this meeting", rename.AddToPeopleLabel("Morgan"));
        Assert.Equal(["Alex"], rename.Matching("alex@").Select(person => person.Name));
    }
}
