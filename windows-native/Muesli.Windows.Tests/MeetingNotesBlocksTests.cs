using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingNotesBlocksTests
{
    [Fact]
    public void NotesAreReadAsHeadingsListsChecklistsAndText()
    {
        var blocks = MeetingNotesBlocks.Parse("# Title\n\nHello **there**\n- one\n  - nested\n* star\n- [ ] open\n- [x] done\n1. first\n> said\n---\n###### deep");
        Assert.Equal(
            [
                MeetingNotesBlockKind.Heading, MeetingNotesBlockKind.Blank, MeetingNotesBlockKind.Text, MeetingNotesBlockKind.Bullet,
                MeetingNotesBlockKind.Bullet, MeetingNotesBlockKind.Bullet, MeetingNotesBlockKind.Checklist, MeetingNotesBlockKind.Checklist,
                MeetingNotesBlockKind.Numbered, MeetingNotesBlockKind.Quote, MeetingNotesBlockKind.Rule, MeetingNotesBlockKind.Heading
            ],
            blocks.Select(block => block.Kind));
        Assert.Equal((1, "nested"), (blocks[4].Indent, blocks[4].Text));
        Assert.Equal((false, "open", true, "done"), (blocks[6].IsChecked, blocks[6].Text, blocks[7].IsChecked, blocks[7].Text));
        Assert.Equal(("1.", "first"), (blocks[8].Marker, blocks[8].Text));
        Assert.Equal((6, "deep"), (blocks[11].Level, blocks[11].Text));
    }

    [Theory]
    [InlineData("#hashtag")]
    [InlineData("-5 degrees")]
    [InlineData("- ")]
    [InlineData("2026 was good")]
    public void TextThatOnlyLooksLikeMarkupStaysText(string line) =>
        Assert.Equal((MeetingNotesBlockKind.Text, line.Trim()), (MeetingNotesBlocks.Parse(line)[0].Kind, MeetingNotesBlocks.Parse(line)[0].Text));

    [Fact]
    public void TablesAndCodeSpanTheirSourceLines()
    {
        var blocks = MeetingNotesBlocks.Parse("| Owner | Task |\n|---|:-:|\n| Alex | a \\| b |\n| Sam |\n\n```cs\n- [ ] not a task\n```\nend");
        Assert.Equal((MeetingNotesBlockKind.Table, 0, 4), (blocks[0].Kind, blocks[0].Line, blocks[0].LineCount));
        Assert.Equal(["Owner", "Task"], blocks[0].Rows[0]);
        Assert.Equal(["Alex", "a | b"], blocks[0].Rows[1]);
        Assert.Equal(["Sam", ""], blocks[0].Rows[2]);
        Assert.Equal((MeetingNotesBlockKind.Code, 5, 3, "- [ ] not a task"), (blocks[2].Kind, blocks[2].Line, blocks[2].LineCount, blocks[2].Text));
        Assert.Equal((MeetingNotesBlockKind.Text, 8), (blocks[3].Kind, blocks[3].Line));
    }

    [Fact]
    public void AnUnclosedCodeFenceNeverHidesTheRestOfTheNotes() =>
        Assert.Equal(MeetingNotesBlockKind.Checklist, MeetingNotesBlocks.Parse("```\n- [ ] task")[1].Kind);

    [Fact]
    public void TickingAnItemChangesOnlyItsMark()
    {
        const string notes = "## Tasks\r\n  - [ ]  Alex:  confirm\t\r\n\r\n* [X] Sam\n- [ ] last  ";
        Assert.Equal("## Tasks\r\n  - [x]  Alex:  confirm\t\r\n\r\n* [X] Sam\n- [ ] last  ", MeetingNotesBlocks.SetChecked(notes, 1, true));
        Assert.Equal("## Tasks\r\n  - [ ]  Alex:  confirm\t\r\n\r\n* [ ] Sam\n- [ ] last  ", MeetingNotesBlocks.SetChecked(notes, 3, false));
        Assert.Equal("## Tasks\r\n  - [ ]  Alex:  confirm\t\r\n\r\n* [X] Sam\n- [x] last  ", MeetingNotesBlocks.SetChecked(notes, 4, true));
        Assert.Equal(notes, MeetingNotesBlocks.SetChecked(notes, 0, true));
        Assert.Equal(notes, MeetingNotesBlocks.SetChecked(notes, 40, true));
    }

    [Fact]
    public void EditingOneLineLeavesEveryOtherLineAsItWasWritten()
    {
        const string source = "* star  \r\n\t- [X] tab\r\nplain\r\n+ plus\r\n__bold__";
        string[] shown = ["- star  ", "\t- [x] tab", "plain", "- plus", "**bold**"];
        Assert.Equal(source, TextLines.Merge(source, shown, shown));
        Assert.Equal("* star  \r\n\t- [X] tab\r\nplainer\r\n+ plus\r\n__bold__", TextLines.Merge(source, shown, ["- star  ", "\t- [x] tab", "plainer", "- plus", "**bold**"]));
        Assert.Equal("* star  \r\nplain\r\n\t- [X] tab\r\nnew\r\n__bold__", TextLines.Merge(source, shown, ["- star  ", "plain", "\t- [x] tab", "new", "**bold**"]));
        Assert.Equal("a\r\nb\nc", TextLines.Merge("a\r\nb\nc", "a\rb\rc"));
        Assert.Equal("a\r\nb\r\nd", TextLines.Merge("a\r\nb\nc", "a\rb\rd"));
        Assert.Equal("new", TextLines.Merge("", "new"));
    }

    [Theory]
    [InlineData("  - nested", "  • nested", "  - nested")]
    [InlineData("\t- [ ] nested", "\t☐ nested", "\t- [ ] nested")]
    [InlineData("* star", "• star", "- star")]
    [InlineData("- [X] done", "☑ done", "- [x] done")]
    public void ListItemsKeepTheirIndentInTheEditor(string source, string shown, string written)
    {
        var line = MeetingNotesRichText.ParseLine(source);
        Assert.Equal(shown, string.Concat(line.Runs.Select(run => run.Text)));
        Assert.Equal(written, MeetingNotesRichText.SerializeLine(line));
    }

    [Fact]
    public void WritingTheNotesAgainKeepsTheItemsThatWereAlreadyDone()
    {
        const string before = "- [x] Send the **budget** to Alex.\n- [ ] Book a room\n- [x] Call Sam\n- [x] Call Sam";
        const string after = "## Tasks\n- [ ] Send the budget to Alex\n- [ ] Book a room\n- [ ] Call Sam\n- [ ] Call Sam\n- [ ] Call Sam\n- [ ] New";
        Assert.Equal(
            "## Tasks\n- [x] Send the budget to Alex\n- [ ] Book a room\n- [x] Call Sam\n- [x] Call Sam\n- [ ] Call Sam\n- [ ] New",
            MeetingNotesBlocks.CarryChecks(before, after));
        Assert.Equal(after, MeetingNotesBlocks.CarryChecks("", after));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 1)]
    [InlineData(5, 2)]
    [InlineData(6, 2)]
    public void OffsetsMapToTheirSourceLine(int offset, int line) => Assert.Equal(line, MeetingNotesBlocks.LineOf("a\r\nb\nc", offset));

    [Theory]
    [InlineData("the snake_case_name stays")]
    [InlineData("3 * 4 * 5")]
    [InlineData("2 ** 3 ** 4")]
    public void MarkersInsideWordsOrBetweenSpacesStayLiteral(string text)
    {
        var run = Assert.Single(MeetingNotesRichText.ParseInline(text));
        Assert.Equal(new MeetingNoteRun(text), run);
    }

    [Fact]
    public void EmphasisStillWorksNextToPunctuation()
    {
        var runs = MeetingNotesRichText.ParseInline("(_soon_), **bold** `a_b`");
        Assert.Equal(["(", "soon", "), ", "bold", " ", "a_b"], runs.Select(run => run.Text));
        Assert.True(runs[1].Italic && runs[3].Bold && runs[5].Code);
    }
}
