using System.Text;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

// The general chat and its tools, as macOS e4a58e1 has them: saved history, model-written SQL, settings,
// skills and attached files. Everything runs against an in-memory library and scripted replies.
public sealed class ChatHarnessToolTests : IDisposable
{
    private sealed class Scripted(params string[] replies) : IMeetingTextGenerator
    {
        private readonly Queue<string> _replies = new(replies);
        public List<MeetingTextGenerationRequest> Requests { get; } = [];
        public string Provider { get; init; } = "openai";
        public string Model => "test";

        public Task<string> GenerateAsync(MeetingTextGenerationRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_replies.Dequeue());
        }
    }

    private readonly MuesliPersistenceStore _persistence = MuesliPersistenceStore.OpenInMemory();
    private readonly SqliteLibraryHistoryAdapter _library;
    private readonly MeetingChatStore _chat;
    private readonly string _folder = Directory.CreateTempSubdirectory("muesli-chat-tests-").FullName;

    public ChatHarnessToolTests()
    {
        _library = new SqliteLibraryHistoryAdapter(_persistence);
        _chat = new MeetingChatStore(_persistence.Database);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private void Dictate(string id, string text, string app = "Slack") =>
        _library.AppendDictation(new PersistedDictation(id, DateTime.UtcNow.AddHours(-1), text, 6_000, "test", AppId: app.ToLowerInvariant(), AppName: app));

    /// <summary>A chat with nothing attached, as the Chat page starts one.</summary>
    private (MeetingChatEngine Engine, MeetingChatTurn Turn) General(string question, MeetingChatServices? services = null)
    {
        var engine = new MeetingChatEngine(_chat, services ?? new MeetingChatServices());
        var session = _chat.CreateSession(MeetingChatScopePolicy.Empty, "New chat", allowsRequestedMeetingDiscovery: true);
        return (engine, _chat.BeginTurn(session.Id, question, MeetingChatScopePolicy.Empty, "openai", "test", Guid.NewGuid(), skillRecentMeetingScope: MeetingChatScope.All));
    }

    private MeetingChatTurn Stored(MeetingChatTurn turn) => _chat.Turns(turn.SessionId).Single();

    private string FileWith(string name, string text)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    // ── General chat ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnOrdinaryQuestionIsAnsweredWithoutSendingSavedHistory()
    {
        Dictate("d1", "Private launch codeword is marigold.");
        var (engine, turn) = General("What is 2 + 2?");
        var generator = new Scripted("""{"status":"conversation","markdown":"4"}""");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        Assert.Equal("4", Stored(turn).OriginalAnswer);
        Assert.DoesNotContain("marigold", Assert.Single(generator.Requests).User);
    }

    [Fact]
    public async Task DictationsAreSearchedOnRequestAndDeletingOneRemovesTheAnswer()
    {
        Dictate("d1", "The launch codeword is marigold.");
        Dictate("d2", "Buy milk.");
        var (engine, turn) = General("What was the codeword?");
        var generator = new Scripted("""{"tool":"search_history","kind":"dictation","query":"codeword"}""",
            """{"status":"conversation","markdown":"You dictated that it is marigold."}""");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        Assert.Contains("marigold", generator.Requests[1].User);
        Assert.DoesNotContain("Buy milk", generator.Requests[1].User);
        Assert.Equal(MeetingChatTurnState.Completed, Stored(turn).State);

        _persistence.Dictations.Delete("d1");
        Assert.Equal(MeetingChatTurnState.SourceDeleted, Stored(turn).State);
        Assert.Null(Stored(turn).OriginalAnswer);
    }

    [Fact]
    public void DatesReachTheModelInLocalTime()
    {
        var at = new DateTimeOffset(2026, 12, 21, 20, 18, 0, TimeSpan.Zero);
        var sent = MeetingChatPassages.LocalIso(at);
        Assert.StartsWith(at.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm"), sent);
        Assert.Equal(at, DateTimeOffset.Parse(sent, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task TheModelsSqlRunsOverSavedHistory()
    {
        Dictate("d1", "one two three");
        Dictate("d2", "four five", app: "Word");
        var (engine, turn) = General("Where do I dictate most?");
        var generator = new Scripted("""{"tool":"query_history_sql","sql":"SELECT app, COUNT(*) AS n FROM dictations GROUP BY app ORDER BY app"}""",
            """{"status":"conversation","markdown":"Evenly between Slack and Word."}""");
        await engine.AnswerAsync(turn, generator, isDraft: false);
        Assert.Contains("Slack", generator.Requests[1].User);
        Assert.Contains("Word", generator.Requests[1].User);
        Assert.Equal(MeetingChatTurnState.Completed, Stored(turn).State);
    }

    [Theory]
    [InlineData("DELETE FROM dictations")]
    [InlineData("SELECT * FROM dictations; DROP TABLE dictations")]
    [InlineData("ATTACH DATABASE 'other.db' AS other")]
    [InlineData("SELECT * FROM sqlite_master")]
    [InlineData("PRAGMA table_info(dictations)")]
    [InlineData("SELECT load_extension('evil')")]
    public void SqlThatIsNotAReadOfTheHistoryTablesIsRefused(string sql)
    {
        using var query = new ChatHistorySql(new HistoryQueryWork());
        Assert.ThrowsAny<Exception>(() => { query.Plan(sql); query.Run(sql); });
    }

    // ── Settings ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void SettingsChangeOnlyThroughTheListedValues()
    {
        var settings = new MuesliSettings { Theme = "dark" };
        var catalog = new ChatSettingsCatalog(() => settings, changed => settings = changed);
        Assert.Contains("\"theme\"", catalog.Execute(new(ChatSettingsAction.List, "dark mode")));
        Assert.Contains("\"saved\":true", catalog.Execute(new(ChatSettingsAction.Set, "theme", "Light")));
        Assert.Equal("light", settings.Theme);
        Assert.Contains("Not changed", catalog.Execute(new(ChatSettingsAction.Set, "theme", "purple")));
        foreach (var hidden in new[] { "meetingSummaryProvider", "openAIApiKey", "share_usage_analytics", "start_at_login" })
            Assert.Contains("error", catalog.Execute(new(ChatSettingsAction.Set, hidden, "true")));
        Assert.Equal("light", settings.Theme);
    }

    // ── Skills ──────────────────────────────────────────────────────────────────────────────────

    private static readonly IReadOnlyList<ChatSkill> Catalog = ChatSkill.Catalog(
        [new PersistedMeetingTemplate { Id = "template_abc", Name = "Standup", Prompt = "Summarize my day in three bullets." }]);

    [Fact]
    public void APersonalSkillKnowsTheTemplateItCameFrom()
    {
        // The tag cannot hold the underscore, so it is not the template's id.
        var skill = Assert.Single(Catalog, item => item.IsPersonal);
        Assert.Equal("template_abc", skill.TemplateId);
        Assert.DoesNotContain("_", skill.Id);
    }

    [Fact]
    public void SkillsAndTemplatesShowTheirOwnIcons()
    {
        string Glyph(string title) => Catalog.Single(skill => skill.Title == title).Glyph;
        Assert.Equal(MeetingTemplateEditing.Icon("sparkles").Glyph, Glyph("Daily recap"));
        Assert.Equal(MeetingTemplateEditing.Icon("square.and.pencil").Glyph, Glyph("Standup"));
        Assert.Equal(MeetingTemplateEditing.BuiltInIcon("1:1")!.Glyph, Glyph("1:1"));
        Assert.NotEqual(Glyph("Daily recap"), Glyph("Find meetings"));
    }

    [Fact]
    public void SkillTagsShowAsAChipAndStayInTheDraft()
    {
        var brief = ChatComposerText.From("$project-brief Atlas\nlaunch", Catalog);
        Assert.Equal("Project brief", brief.Skill?.Title);
        Assert.Equal("Atlas\nlaunch", brief.Text);
        Assert.Equal("$project-brief Atlas\nlaunch", brief.Draft);
        Assert.Null(ChatComposerText.From("$project-brief", Catalog).Skill);
        Assert.Null(ChatComposerText.From("$5 is the price", Catalog).Skill);
        Assert.Contains(Catalog, skill => skill is { IsPersonal: true, Title: "Standup" });
    }

    [Fact]
    public void TheSkillMenuOpensOnlyForASlashThatStartsALine()
    {
        var query = ChatSkillQuery.Find("hello\r/pro", 10, 0);
        Assert.Equal("pro", query?.Query);
        Assert.Equal("hello\r", query!.RemovingFrom("hello\r/pro"));
        Assert.Contains(query.Matches(Catalog), skill => skill.Id == "project-brief");
        Assert.Null(ChatSkillQuery.Find("and/or", 6, 0));
        Assert.Null(ChatSkillQuery.Find("/usr/bin", 8, 0));
    }

    [Fact]
    public void ImportedSkillsTakeTheirNameFromTheFrontMatter()
    {
        var draft = ChatSkillDraft.Import(FileWith("skill.md", "---\nname: \"Release notes\"\ndescription: x\n---\n\nWrite release notes.\n"));
        Assert.Equal(("Release notes", "Write release notes."), (draft.Name, draft.Prompt));
        Assert.Equal("plain", ChatSkillDraft.Import(FileWith("plain.md", "Just do it.")).Name);
        File.WriteAllBytes(Path.Combine(_folder, "bad.md"), [0xFF, 0xFE, 0x00, 0xD8]);
        Assert.Throws<InvalidDataException>(() => ChatSkillDraft.Import(Path.Combine(_folder, "bad.md")));
        Assert.Throws<InvalidDataException>(() => ChatSkillDraft.Import(FileWith("big.md", new string('a', ChatSkillDraft.MaximumImportBytes + 1))));
    }

    // ── Files ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AttachedTextIsReadThroughTheDocumentTool()
    {
        var file = Assert.Single(await ChatFileReader.ReferencesAsync([FileWith("plan.txt", "The budget is 12,000 dollars.")], []));
        var tools = new ChatDocumentTools([file], supportsVision: false, media: null);
        var (output, images) = await tools.ExecuteAsync(new ChatDocumentRequest.Read(file.Id, 1, 0, null), CancellationToken.None);
        Assert.Contains("12,000 dollars", output);
        Assert.Empty(images);
        var (refused, _) = await tools.ExecuteAsync(new ChatDocumentRequest.Read("not-attached", 1, 0, null), CancellationToken.None);
        Assert.Contains("\"error\"", refused);
        Assert.DoesNotContain("12,000", refused);
    }

    [Fact]
    public async Task AFileThatChangedOrIsNotSupportedIsRefused()
    {
        var path = FileWith("plan.txt", "before");
        var file = Assert.Single(await ChatFileReader.ReferencesAsync([path], []));
        await ChatFileReader.ValidateAsync([file]);
        File.WriteAllText(path, "after!");
        await Assert.ThrowsAsync<ChatFileException>(() => ChatFileReader.ValidateAsync([file]));
        await Assert.ThrowsAsync<ChatFileException>(() => ChatFileReader.ReferencesAsync([FileWith("run.exe", "x")], []));
        var many = Enumerable.Range(0, ChatFileReader.MaximumFiles + 1).Select(index => FileWith($"{index}.txt", $"text {index}")).ToList();
        await Assert.ThrowsAsync<ChatFileException>(() => ChatFileReader.ReferencesAsync(many, []));
    }

    private sealed class Photos : IChatMediaReader
    {
        public Task<byte[]> ReadImageAsync(string path, int maximumPixels, CancellationToken cancellationToken) => File.ReadAllBytesAsync(path, cancellationToken);
        public Task<IChatPdf> OpenPdfAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImageFromAnEarlierMessageCanBeOpenedAgain(bool providerSeesImages)
    {
        const string reply = """{"status":"conversation","markdown":"Done."}""";
        var image = Assert.Single(await ChatFileReader.ReferencesAsync([FileWith("whiteboard.png", "pixels")], []));
        var engine = new MeetingChatEngine(_chat, new MeetingChatServices { Media = new Photos() });
        var session = _chat.CreateSession(MeetingChatScopePolicy.Empty, "New chat", allowsRequestedMeetingDiscovery: true);
        MeetingChatTurn Ask(string question, params ChatFileReference[] files) =>
            _chat.BeginTurn(session.Id, question, MeetingChatScopePolicy.Empty, "openai", "test", Guid.NewGuid(), files, skillRecentMeetingScope: MeetingChatScope.All);

        var first = new Scripted(reply);
        await engine.AnswerAsync(Ask("What is this?", image), first, isDraft: false);
        Assert.Single(first.Requests[0].Images);
        Assert.DoesNotContain("view_image", first.Requests[0].System);

        var view = $$"""{"tool":"view_image","document_id":"{{image.Id}}"}""";
        var second = providerSeesImages ? new Scripted(view, reply) : new Scripted(reply) { Provider = "ollama" };
        await engine.AnswerAsync(Ask("What color is the arrow?"), second, isDraft: false);
        // Nothing is sent again until the model asks for it.
        Assert.Empty(second.Requests[0].Images);
        Assert.Equal(providerSeesImages, second.Requests[0].System.Contains("view_image") && second.Requests[0].User.Contains("whiteboard.png"));
        if (providerSeesImages) Assert.Equal("pixels", Encoding.UTF8.GetString(Assert.Single(second.Requests[1].Images).Data));
        Assert.All(_chat.Turns(session.Id), turn => Assert.Equal(MeetingChatTurnState.Completed, turn.State));
    }

    [Fact]
    public async Task EarlierImagesAreBoundedAndOnlyListedOnesOpen()
    {
        var files = await ChatFileReader.ReferencesAsync([FileWith("a.png", "a"), FileWith("notes.txt", "text")], []);
        var tools = new ChatDocumentTools(files, supportsVision: true, new Photos());
        for (var index = 0; index < 3; index++) Assert.Single((await tools.ExecuteAsync(new ChatDocumentRequest.ViewImage(files[0].Id), default)).Images);
        Assert.Contains("image_budget_exhausted", (await tools.ExecuteAsync(new ChatDocumentRequest.ViewImage(files[0].Id), default)).Output);
        Assert.Contains("unknown_image", (await tools.ExecuteAsync(new ChatDocumentRequest.ViewImage(files[1].Id), default)).Output);
        Assert.Contains("unknown_document", (await tools.ExecuteAsync(new ChatDocumentRequest.Read(files[0].Id, 1, 0, null), default)).Output);
    }

    [Fact]
    public void PdfTextIsReadPageByPage()
    {
        var path = Path.Combine(_folder, "notes.pdf");
        MeetingDocumentWriter.Write("# Atlas\n\nLaunch moves to January.", path);
        using var pdf = PdfTextReader.TryOpen(File.ReadAllBytes(path));
        Assert.NotNull(pdf);
        Assert.Equal(1, pdf.PageCount);
        Assert.Contains("Launch moves to January", pdf.Text(1));
        Assert.Null(PdfTextReader.TryOpen(Encoding.ASCII.GetBytes("not a pdf")));
    }

    // ── Presentation ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AnswersKeepCodeAndLoseModelLinksAndTags()
    {
        const string answer = "Use `List<string>` when x < 5 and y > 3.\n```\nitems[0](x) <b>\n```\nSee [site](https://evil.example) <script>x</script>";
        var shown = MeetingChatClient.DisplayText(answer);
        Assert.Contains("`List<string>` when x < 5 and y > 3", shown);
        Assert.Contains("items[0](x) <b>", shown);
        Assert.DoesNotContain("evil.example", shown);
        Assert.DoesNotContain("<script>", shown);
    }

    [Fact]
    public void MarkdownSplitsIntoTextCodeAndTables()
    {
        var blocks = ChatMarkdown.Parse("Intro\n```python\nprint(1)\n\nprint(2)\n```\n| A | B |\n|---|---|\n| 1 | 2 |\nEnd");
        Assert.Equal("print(1)\n\nprint(2)", Assert.Single(blocks.OfType<ChatMarkdownBlock.Code>()).Text);
        var table = Assert.Single(blocks.OfType<ChatMarkdownBlock.Table>());
        Assert.Equal([["A", "B"], ["1", "2"]], table.Rows.Select(row => row.ToArray()));
        // An answer that is still streaming has no closing fence yet.
        Assert.Equal("a = 1", Assert.Single(ChatMarkdown.Parse("```\na = 1").OfType<ChatMarkdownBlock.Code>()).Text.TrimEnd());
        Assert.Equal(1, ChatMarkdown.ParseLine("  - nested").Indent);
        Assert.Equal("snake_case_name", string.Concat(ChatMarkdown.ParseLine("snake_case_name").Line.Runs.Select(run => run.Text)));
    }

    [Fact]
    public void MarkdownKeepsQuotedLinesTogetherWithoutTheirMarks()
    {
        var blocks = ChatMarkdown.Parse("Before\n> We would have one **spare** day.\n>\n> So it holds.\nAfter\n```\n> code\n```");
        Assert.Equal("We would have one **spare** day.\n\nSo it holds.", Assert.Single(blocks.OfType<ChatMarkdownBlock.Quote>()).Text);
        Assert.Equal(["Before", "After"], blocks.OfType<ChatMarkdownBlock.Line>().Select(line => line.Text));
        Assert.Equal("> code", Assert.Single(blocks.OfType<ChatMarkdownBlock.Code>()).Text);
    }

    [Theory]
    [InlineData("- point", "•", "point")]
    [InlineData("  * nested", "•", "nested")]
    [InlineData("12. twelfth", "12.", "twelfth")]
    [InlineData("- [ ] open", "☐", "open")]
    [InlineData("- [x] done", "☑", "done")]
    [InlineData("2026 was good", "", "2026 was good")]
    [InlineData("## Decisions", "", "Decisions")]
    public void MarkdownSeparatesAListMarkerFromItsText(string source, string marker, string text)
    {
        var parsed = ChatMarkdown.ParseLine(source);
        Assert.Equal(marker, parsed.Marker);
        Assert.Equal(text, string.Concat(parsed.Line.Runs.Select(run => run.Text)));
    }

    [Fact]
    public void ScopeLabelsAndDateLimitsDescribeWhatCanBeSearched()
    {
        string Label(MeetingChatScope scope, bool general = false) => MeetingChatScopePresentation.ScopeLabel(scope, general, id => id == "f" ? "Atlas" : null, []);
        Assert.Equal("Saved history", Label(MeetingChatScopePolicy.Empty, general: true));
        Assert.Equal("No meetings selected", Label(MeetingChatScopePolicy.Empty));
        Assert.Contains("Atlas", Label(new MeetingChatScope(MeetingChatSelection.Folder("f"))));

        var now = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(now.ToLocalTime().Date, MeetingChatScopePolicy.DateBounds([], now).Today);
        Assert.False(MeetingChatScopePolicy.ValidDates(MeetingChatScope.All with { StartDate = now, EndDateExclusive = now.AddDays(-1) }, now));
    }
}
