using System.Linq;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class MeetingFolderTreeTests
{
    private static readonly PersistedMeetingFolder[] Folders =
    [
        new("work", "Work"),
        new("client", "Client", "work"),
        new("notes", "Notes", "client"),
        new("archive", "Archive", "work"),
        new("home", "Home"),
        new("lost", "Lost", "missing")
    ];

    private static string[] Ids(MeetingFolderTree tree) => tree.Rows().Select(row => row.Folder.Id).ToArray();

    [Fact]
    public void Folders_without_a_saved_order_are_alphabetical_inside_their_parent()
    {
        var tree = new MeetingFolderTree(Folders);
        Assert.Equal(["home", "lost", "work", "archive", "client", "notes"], Ids(tree));
        Assert.Equal([0, 0, 0, 1, 1, 2], tree.Rows().Select(row => row.Depth));
        Assert.Equal("Work / Client / Notes", tree.Path("notes"));
    }

    [Fact]
    public void Collapsed_folders_hide_every_descendant()
    {
        var rows = new MeetingFolderTree(Folders).Rows(new HashSet<string> { "work" });
        Assert.Equal(["home", "lost", "work"], rows.Select(row => row.Folder.Id));
        Assert.True(rows[^1] is { HasChildren: true, IsCollapsed: true });
    }

    [Fact]
    public void Dragging_reorders_siblings_and_carries_the_subtree()
    {
        var tree = new MeetingFolderTree(Folders);
        var order = tree.Reorder("work", "home", after: false);
        Assert.Equal(["work", "archive", "client", "notes", "home", "lost"], order);
        Assert.Equal(order, Ids(new MeetingFolderTree(Folders, order)));
        Assert.Equal(["lost", "work", "archive", "client", "notes", "home"], tree.Reorder("home", "work", after: true));
    }

    [Fact]
    public void Folders_with_different_parents_cannot_be_reordered()
    {
        var tree = new MeetingFolderTree(Folders);
        Assert.False(tree.CanReorder("notes", "home"));
        Assert.Null(tree.Reorder("notes", "home", after: true));
        Assert.Null(tree.Reorder("home", "home", after: true));
        Assert.Null(tree.Reorder("home", "lost", after: false));
    }

    [Fact]
    public void Keyboard_moves_stop_at_the_first_and_last_sibling()
    {
        var tree = new MeetingFolderTree(Folders);
        Assert.Null(tree.MoveAmongSiblings("archive", -1));
        Assert.Equal(["home", "lost", "work", "client", "notes", "archive"], tree.MoveAmongSiblings("archive", 1));
        Assert.Null(tree.MoveAmongSiblings("client", 1));
    }

    [Fact]
    public void A_folder_cannot_move_into_itself_its_subtree_or_its_current_parent() =>
        Assert.Equal(["home", "lost", "archive"], new MeetingFolderTree(Folders).MoveTargets("client").Select(folder => folder.Id));

    [Fact]
    public void Broken_hierarchies_never_hide_a_folder()
    {
        PersistedMeetingFolder[] cycle = [new("a", "A", "b"), new("b", "B", "a")];
        Assert.Equal(["a", "b"], Ids(new MeetingFolderTree(cycle)));
    }

    [Theory]
    [InlineData("  ", "Enter a folder name.")]
    [InlineData("all meetings", "“All Meetings” is the name of the whole library.")]
    [InlineData("archive", "“archive” already exists in “Work”.")]
    [InlineData("Home", null)]
    public void Renaming_is_checked_against_siblings_only(string name, string? expected) =>
        Assert.Equal(expected, MeetingFolderNames.Problem(Folders, "client", "work", name));

    [Fact]
    public void New_folders_get_a_free_name()
    {
        Assert.Equal("New Folder", MeetingFolderNames.NextNewFolderName(Folders, null));
        PersistedMeetingFolder[] taken = [new("1", "New Folder"), new("2", "new folder 2"), new("3", "New Folder 3", "1")];
        Assert.Equal("New Folder 3", MeetingFolderNames.NextNewFolderName(taken, null));
    }

    [Theory]
    [InlineData(0, "This folder will be permanently removed. Subfolders will be kept.")]
    [InlineData(1, "1 meeting in this folder will be moved to Unfiled. Subfolders will be kept.")]
    [InlineData(4, "4 meetings in this folder will be moved to Unfiled. Subfolders will be kept.")]
    public void Deleting_says_what_happens_to_the_meetings(int count, string expected) =>
        Assert.Equal(expected, MeetingFolderNames.DeletionMessage(count));
}
