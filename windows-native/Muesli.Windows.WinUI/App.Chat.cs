using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Mcp;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI;

public partial class App
{
    private static LibraryActivityWatcher? _chatActivity;
    private static int _chatRefreshQueued;

    /// <summary>
    /// The one chat behind the Chat page and the composer docked under the other pages, so an answer goes on
    /// while the user moves around. Null only when the library is not the SQLite one.
    /// </summary>
    public static MeetingChatCoordinator? MeetingChat { get; private set; }

    /// <summary>The MCP servers the user connected to chat. Their credentials are in Windows Credential Manager.</summary>
    public static McpConnections McpConnections => field ??= new McpConnections(
        new McpConnectionStore(Library.Profile.RootDirectory, new WindowsCredentialSecretStore(Library.Profile.RootDirectory)), new McpProcessLauncher());

    public static void LogMcp(string message) => ((App)Current)._log.Info(message);

    /// <summary>Reads images and PDFs attached to a chat, and draws their previews.</summary>
    public static ChatMediaReader ChatMedia { get; } = new();

    private static void StartMeetingChat()
    {
        if (Library.History is not SqliteLibraryHistoryAdapter history) return;
        // The meeting shortcut and the dialogs are created later in startup than chat, so they are looked up when they are needed.
        var settings = WinUiChatSettings.Create(Settings, Models, Dictation, Library, () => MeetingHotkey?.Register() is null, () => MeetingHotkey?.IsRegistered == true,
            dialogs: () => Dialogs, startup: Startup,
            open: async (route, cancellationToken) => (Window as MainWindow)?.ShellPage is { } shell && await shell.ShowSettingAsync(route, cancellationToken));
        IReadOnlyList<ChatSkill>? skills = null;
        long skillsRevision = -1;
        MeetingChat = new MeetingChatCoordinator(
            new MeetingChatStore(history.Store.Database),
            () => new MeetingSummaryTextGenerator(Settings.Load()),
            action => UiDispatcher.TryEnqueue(action),
            new MeetingChatServices
            {
                Media = ChatMedia,
                Mcp = McpConnections,
                Log = LogChat,
                // Saving a setting tells open pages about it, so it happens on their thread, also after the user was asked.
                Settings = async (call, cancellationToken) =>
                {
                    Task<string>? running = null;
                    await UiDispatcher.EnqueueAsync(() => running = settings.ExecuteAsync(call, cancellationToken), cancellationToken);
                    return await running!;
                },
                Skills = () =>
                {
                    var revision = Library.Revision;
                    if (skills is null || skillsRevision != revision) (skills, skillsRevision) = (ChatSkill.Catalog(Library.LoadMeetingTemplates()), revision);
                    return skills;
                }
            });
        // An answer must not go on using a meeting or dictation that was edited or deleted meanwhile.
        Library.HistoryChanged += QueueChatRefresh;
        _chatActivity = new LibraryActivityWatcher(Library, Dictation, Meetings, UiDispatcher, QueueChatRefresh);
        _chatActivity.Start();
        // The shell opened its first page before there was a chat to dock under it.
        (Window as MainWindow)?.ShellPage?.UpdateDockedChat();
    }

    private static void LogChat(string message) => ((App)Current)._log.Info(message);

    private static void QueueChatRefresh()
    {
        if (Interlocked.Exchange(ref _chatRefreshQueued, 1) == 1) return;
        if (!UiDispatcher.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _chatRefreshQueued, 0);
                MeetingChat?.RefreshForSourceChanges();
            }))
            Interlocked.Exchange(ref _chatRefreshQueued, 0);
    }
}
