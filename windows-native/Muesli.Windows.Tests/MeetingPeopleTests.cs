using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingPeopleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("muesli-people").FullName;
    private readonly HashSet<string> _meetings = ["m1", "m2", "m3"];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private MeetingPeopleDirectory ReadDirectory() => MeetingPeople.Read(_root, _meetings);

    private MeetingPerson Person(string name) => ReadDirectory().People.Single(person => person.Name == name);

    [Fact]
    public void The_same_name_and_email_is_one_person_across_meetings()
    {
        MeetingParticipants.Add(_root, "m1", "Ada Lovelace", "ada@example.com");
        MeetingParticipants.Add(_root, "m2", "ada lovelace", "ADA@example.com");
        MeetingParticipants.Add(_root, "m2", "Grace Hopper", null);

        Assert.Equal(["Ada Lovelace", "Grace Hopper"], ReadDirectory().People.Select(person => person.Name));
        Assert.Equal(["m1", "m2"], Person("Ada Lovelace").MeetingIds);
        Assert.Empty(ReadDirectory().Duplicates);
    }

    [Fact]
    public void People_whose_meetings_are_gone_are_not_listed()
    {
        MeetingParticipants.Add(_root, "m1", "Ada", null);
        MeetingParticipants.Add(_root, "deleted-elsewhere", "Grace", null);

        Assert.Equal("Ada", Assert.Single(ReadDirectory().People).Name);
    }

    [Fact]
    public void Search_matches_every_word_against_the_name_or_an_email()
    {
        MeetingParticipants.Add(_root, "m1", "Zoë Müller", "zoe@example.com");
        var person = Person("Zoë Müller");

        Assert.True(person.Matches("muller zoe"));
        Assert.True(person.Matches("example.com"));
        Assert.True(person.Matches("  "));
        Assert.False(person.Matches("zoe hopper"));
    }

    [Fact]
    public void Only_a_shared_email_suggests_a_duplicate()
    {
        MeetingParticipants.Add(_root, "m1", "Ada Lovelace", "ada@example.com");
        MeetingParticipants.Add(_root, "m2", "Ada L", "ada@example.com");
        MeetingParticipants.Add(_root, "m3", "Ada Lovelace", null);

        var pair = Assert.Single(ReadDirectory().Duplicates);
        Assert.Equal(["Ada L", "Ada Lovelace"], new[] { pair.First.Name, pair.Second.Name });
        Assert.Equal("ada@example.com", pair.SharedEmail);
        Assert.Throws<InvalidOperationException>(() =>
            MeetingPeople.Merge(_root, pair.First, ReadDirectory().People.Single(person => person.Email is null)));
    }

    [Fact]
    public void Merging_combines_meetings_under_the_chosen_name_and_undo_separates_them_again()
    {
        MeetingParticipants.Add(_root, "m1", "Ada Lovelace", "ada@example.com");
        MeetingParticipants.Add(_root, "m2", "Ada L", "ada@example.com");
        MeetingPeople.Merge(_root, Person("Ada L"), Person("Ada Lovelace"));

        var merged = Assert.Single(ReadDirectory().People);
        Assert.Equal("Ada L", merged.Name);
        Assert.Equal(["m1", "m2"], merged.MeetingIds.Order());
        Assert.Empty(ReadDirectory().Duplicates);
        Assert.Equal("Ada Lovelace", MeetingParticipants.Load(_root, "m1").Single().Name);

        var merge = Assert.Single(ReadDirectory().Merges);
        Assert.Equal(("Ada Lovelace", "Ada L"), (merge.SourceName, merge.TargetName));
        MeetingPeople.UndoMerge(_root, merge.Id);
        Assert.Equal(["Ada L", "Ada Lovelace"], ReadDirectory().People.Select(person => person.Name));
        Assert.Empty(ReadDirectory().Merges);
    }

    [Fact]
    public void Chained_merges_can_be_undone_in_any_order()
    {
        MeetingParticipants.Add(_root, "m1", "A", "same@example.com");
        MeetingParticipants.Add(_root, "m2", "B", "same@example.com");
        MeetingParticipants.Add(_root, "m3", "C", "same@example.com");
        MeetingPeople.Merge(_root, Person("B"), Person("A"));
        MeetingPeople.Merge(_root, Person("C"), Person("B"));
        Assert.Equal(["m1", "m2", "m3"], Assert.Single(ReadDirectory().People).MeetingIds.Order());

        MeetingPeople.UndoMerge(_root, ReadDirectory().Merges.Single(merge => merge.SourceName == "A").Id);
        Assert.Equal(["m1"], Person("A").MeetingIds);
        Assert.Equal(["m2", "m3"], Person("C").MeetingIds.Order());
    }

    [Fact]
    public void A_stale_review_cannot_merge_someone_twice()
    {
        MeetingParticipants.Add(_root, "m1", "A", "same@example.com");
        MeetingParticipants.Add(_root, "m2", "B", "same@example.com");
        var (first, second) = (Person("A"), Person("B"));
        MeetingPeople.Merge(_root, first, second);

        Assert.Throws<InvalidOperationException>(() => MeetingPeople.Merge(_root, second, first));
        Assert.Throws<InvalidOperationException>(() => MeetingPeople.Merge(_root, first, first));
    }

    [Fact]
    public void Deleting_a_merged_person_unlinks_every_identity_and_keeps_other_people()
    {
        MeetingParticipants.Add(_root, "m1", "Ada Lovelace", "ada@example.com");
        MeetingParticipants.Add(_root, "m1", "Grace", null);
        MeetingParticipants.Add(_root, "m2", "Ada L", "ada@example.com");
        MeetingPeople.Merge(_root, Person("Ada Lovelace"), Person("Ada L"));
        MeetingPeople.Delete(_root, Person("Ada Lovelace").Id);

        Assert.Equal("Grace", Assert.Single(ReadDirectory().People).Name);
        Assert.Empty(MeetingParticipants.Load(_root, "m2"));
        Assert.Empty(ReadDirectory().Merges);
        Assert.DoesNotContain("Ada", File.ReadAllText(MeetingPeople.MergesPathFor(_root)));
    }

    [Fact]
    public void Names_leave_the_disk_with_the_meetings_they_came_from()
    {
        MeetingParticipants.Add(_root, "m1", "Ada Lovelace", "ada@example.com");
        MeetingParticipants.Add(_root, "m2", "Ada L", "ada@example.com");
        MeetingPeople.Merge(_root, Person("Ada L"), Person("Ada Lovelace"));

        MeetingParticipants.RemoveMeeting(_root, "m1");
        Assert.DoesNotContain("Lovelace", File.ReadAllText(MeetingPeople.MergesPathFor(_root)));

        MeetingParticipants.Clear(_root);
        Assert.Empty(Directory.EnumerateFiles(_root));
    }

    [Fact]
    public void A_damaged_file_is_set_aside_before_anything_is_written_over_it()
    {
        File.WriteAllText(MeetingParticipants.PathFor(_root), "{\"m1\":[{\"Id\":");
        MeetingParticipants.Add(_root, "m2", "Grace", null);

        Assert.Equal("Grace", Assert.Single(ReadDirectory().People).Name);
        Assert.StartsWith("{\"m1\"", File.ReadAllText(MeetingParticipants.PathFor(_root) + ".damaged"));
    }

    [Fact]
    public void A_file_that_cannot_be_read_right_now_is_never_overwritten()
    {
        MeetingParticipants.Add(_root, "m1", "Ada", null);
        using (new FileStream(MeetingParticipants.PathFor(_root), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => MeetingParticipants.Add(_root, "m2", "Grace", null));
            MeetingParticipants.RemoveMeeting(_root, "m1");
        }

        Assert.Equal("Ada", Assert.Single(ReadDirectory().People).Name);
    }
}
