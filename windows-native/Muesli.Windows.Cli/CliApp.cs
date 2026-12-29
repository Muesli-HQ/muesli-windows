using Microsoft.Data.Sqlite;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Cli;

/// <summary>
/// muesli-cli's commands. Each run prints exactly one JSON document to <c>stdout</c> and returns
/// the exit code; nothing is read from stdin and nothing prompts.
/// </summary>
public static class CliApp
{
    private const string Name = "muesli-cli";
    private const int DefaultLimit = 10;

    private static readonly SpecCommandPayload[] Commands =
    [
        new("spec", "muesli-cli spec",
            "Show all commands, usage, and examples as JSON.",
            ["muesli-cli spec"]),
        new("info", "muesli-cli info [--db-path <path>] [--support-dir <dir>]",
            "Show resolved support and database paths.",
            ["muesli-cli info", "muesli-cli info --support-dir \"%USERPROFILE%\\MuesliDevA\""]),
        new("meetings list", "muesli-cli meetings list [--limit <n>] [--folder-id <id>]",
            "List recent meetings.",
            ["muesli-cli meetings list --limit 5"]),
        new("meetings get", "muesli-cli meetings get <id>",
            "Return a full meeting record.",
            ["muesli-cli meetings get <id from meetings list>"]),
        new("dictations list", "muesli-cli dictations list [--limit <n>]",
            "List recent dictations.",
            ["muesli-cli dictations list --limit 10"]),
        new("dictations get", "muesli-cli dictations get <id>",
            "Return a full dictation record.",
            ["muesli-cli dictations get <id from dictations list>"]),
        new("history sample",
            "muesli-cli history sample --from <iso8601> --until <iso8601> [--sources meetings,dictations] [--query <text>]",
            "Sample an interval of at most 31 days: six equal portions, at most two records per source from each. " +
            "Partial coverage. Name the sources to include; --query narrows them first.",
            ["muesli-cli history sample --from 2026-12-01T00:00:00+05:30 --until 2026-12-02T00:00:00+05:30 --sources meetings,dictations"]),
        new("history read", "muesli-cli history read dictations <id>",
            "Read one current, revisioned text record. For a meeting use meetings get.",
            ["muesli-cli history read dictations <id from history sample>"])
    ];

    // The sources the macOS tool knows that Windows records nothing for. Asking for one is not a
    // mistake, so a skill written for both platforms keeps working here.
    private static readonly string[] SourcesNotOnWindows = ["commands", "quill", "cotypist", "chat", "vidshots"];

    // The usage strings above are the macOS tool's, which leaves these out of most of them. A
    // client that learns the tool from `spec` alone still has to be able to find them.
    private static readonly SpecOptionPayload[] GlobalOptions =
    [
        new("--db-path", "--db-path <path>",
            "Read this database file. Accepted by every command; overrides MUESLI_DB_PATH."),
        new("--support-dir", "--support-dir <dir>",
            "Read the library in this folder (its data\\muesli.db). Accepted by every command; overrides MUESLI_SUPPORT_DIR."),
        new("--profile-root", "--profile-root <dir>",
            "The app's own name for --support-dir.")
    ];

    public static SpecPayload Spec { get; } = new(Commands, GlobalOptions);

    public static int Run(IReadOnlyList<string> arguments, TextWriter stdout, CliHost host)
    {
        if (arguments.Any(argument => argument is "--help" or "-h") || arguments is ["help", ..])
        {
            stdout.WriteLine(HelpText());
            return CliExitCodes.Success;
        }

        if (arguments is ["--version"])
        {
            stdout.WriteLine($"{Name} {host.AppVersion}");
            return CliExitCodes.Success;
        }

        var databasePath = "";
        try
        {
            var (command, rest) = SplitCommand(arguments);
            var parsed = CliArguments.Parse(rest, OptionsFor(command));
            var location = CliLibraryLocation.Resolve(parsed, host);
            databasePath = location.DatabasePath;
            var (data, warnings) = Execute(command, parsed, location, host);
            stdout.WriteLine(CliOutput.Success($"{Name} {command}".TrimEnd(), data, databasePath, warnings, host));
            return CliExitCodes.Success;
        }
        catch (CliException error)
        {
            stdout.WriteLine(CliOutput.Failure(string.Join(' ', arguments.Prepend(Name)), error, databasePath, host));
            return error.ExitCode;
        }
    }

    private static (string Command, IEnumerable<string> Remaining) SplitCommand(IReadOnlyList<string> arguments)
    {
        // With no command at all the macOS tool prints its spec, so `muesli-cli` alone is a
        // discovery call rather than an error.
        if (arguments.Count == 0)
        {
            return ("", []);
        }

        switch (arguments[0])
        {
            case "spec" or "info":
                return (arguments[0], arguments.Skip(1));
            case "meetings" or "dictations":
                if (arguments.Count > 1 && arguments[1] is "list" or "get")
                {
                    return ($"{arguments[0]} {arguments[1]}", arguments.Skip(2));
                }

                throw CliException.Usage($"'{arguments[0]}' needs a subcommand: list or get.");
            case "history":
                if (arguments.Count > 1 && arguments[1] is "sample" or "read")
                {
                    return ($"history {arguments[1]}", arguments.Skip(2));
                }

                throw CliException.Usage("'history' needs a subcommand: sample or read.");
            default:
                throw CliException.Usage($"Unknown command '{arguments[0]}'.");
        }
    }

    private static IReadOnlyCollection<string> OptionsFor(string command) => command switch
    {
        "meetings list" => [.. CliArguments.LibraryOptions, "--limit", "--folder-id"],
        "dictations list" => [.. CliArguments.LibraryOptions, "--limit"],
        "history sample" => [.. CliArguments.LibraryOptions, "--from", "--until", "--sources", "--query"],
        _ => CliArguments.LibraryOptions
    };

    private static (object Data, IReadOnlyList<string> Warnings) Execute(
        string command,
        CliArguments arguments,
        CliLibraryLocation location,
        CliHost host)
    {
        switch (command)
        {
            case "" or "spec":
                NoPositionals(arguments);
                return (Spec, []);
            case "info":
            {
                NoPositionals(arguments);
                var exists = CliLibraryLocation.Probe(location.DatabasePath, host.ReadAttributes, out var problem);
                if (location.IsDefault) problem ??= host.DefaultLibraryProblem();
                return (new InfoPayload
                {
                    SupportDirectory = location.SupportDirectory,
                    DatabasePath = location.DatabasePath,
                    DatabaseExists = exists,
                    ExecutablePath = host.ExecutablePath,
                    AppVersion = host.AppVersion
                }, problem is null ? [] : [problem]);
            }
            case "meetings list":
            {
                NoPositionals(arguments);
                var limit = Limit(arguments);
                var folderId = arguments.Option("--folder-id");
                if (folderId is not null && string.IsNullOrWhiteSpace(folderId))
                {
                    throw CliException.InvalidInput(
                        "--folder-id was given an empty value.",
                        "Pass a folder ID, or leave the option out to list every meeting.");
                }

                return List(location, host, store => store.Meetings
                    .List(new MeetingQuery { Limit = limit, FolderId = folderId, FilterByFolder = folderId is not null })
                    .Select(meeting => MeetingRow(store, meeting))
                    .ToList());
            }
            case "dictations list":
            {
                NoPositionals(arguments);
                var limit = Limit(arguments);
                return List(location, host, store => store.Dictations
                    .List(new DictationQuery { Limit = limit })
                    .Select(dictation => new DictationListRow(dictation))
                    .ToList());
            }
            case "meetings get":
            {
                var id = SingleId(arguments, "meeting");
                return (Read(RequireLibrary(location, host), store =>
                {
                    var detail = store.Meetings.FindDetail(id) ?? throw CliException.NotFound(
                        $"No meeting exists with id {id}.",
                        "Run `muesli-cli meetings list` to find a valid ID.");
                    return new MeetingDetailPayload(detail, Template(store, detail.Meeting));
                }), []);
            }
            case "dictations get":
            {
                var id = SingleId(arguments, "dictation");
                return (Read(RequireLibrary(location, host), store =>
                {
                    var dictation = store.Dictations.Find(id) ?? throw CliException.NotFound(
                        $"No dictation exists with id {id}.",
                        "Run `muesli-cli dictations list` to find a valid ID.");
                    return new DictationDetailPayload(dictation);
                }), []);
            }
            case "history sample":
                return Sample(arguments, location, host);
            case "history read":
            {
                if (arguments.Positionals is not [var kind, var id] || string.IsNullOrWhiteSpace(id))
                {
                    throw CliException.Usage("Pass a kind and one ID: muesli-cli history read dictations <id>.");
                }

                const string missing = "Source is missing, deleted, or no longer valid.";
                if (SourcesNotOnWindows.Contains(kind))
                {
                    throw CliException.NotFound(missing, $"Muesli on Windows records no {kind} history.");
                }

                if (kind != "dictations")
                {
                    throw CliException.InvalidInput(
                        "Choose dictations.",
                        "For a meeting use `muesli-cli meetings get <id>`.");
                }

                return (Read(RequireLibrary(location, host), store =>
                    new LibraryHistoryReader(store).Read(LibraryHistoryKind.Dictations, id) is { } source
                        ? new HistorySourcePayload(source)
                        : throw CliException.NotFound(missing, "Run `muesli-cli dictations list` to find a valid ID.")), []);
            }
            default:
                throw CliException.Usage($"Unknown command '{command}'.");
        }
    }

    private static (object Data, IReadOnlyList<string> Warnings) Sample(
        CliArguments arguments,
        CliLibraryLocation location,
        CliHost host)
    {
        NoPositionals(arguments);
        var from = Instant(arguments, "--from");
        var until = Instant(arguments, "--until");
        var query = arguments.Option("--query") ?? "";
        if (from >= until
            || until - from > LibraryHistoryReader.MaximumInterval
            || System.Text.Encoding.UTF8.GetByteCount(query) > LibraryHistoryReader.MaximumQueryBytes)
        {
            throw CliException.InvalidInput("Choose an interval of at most 31 days and a query of at most 300 bytes.");
        }

        var warnings = new List<string>();
        var kinds = new HashSet<LibraryHistoryKind>();
        foreach (var name in (arguments.Option("--sources") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (name)
            {
                case "meetings":
                    kinds.Add(LibraryHistoryKind.Meetings);
                    break;
                case "dictations":
                    kinds.Add(LibraryHistoryKind.Dictations);
                    break;
                case var other when SourcesNotOnWindows.Contains(other):
                    warnings.Add($"Muesli on Windows records no {other} history; that source is empty.");
                    break;
                default:
                    throw CliException.InvalidInput($"Unknown history source: {name}");
            }
        }

        // As on macOS, an empty selection is never widened to everything. There it still returns
        // screen history; here that leaves nothing, which is worth saying.
        if (kinds.Count == 0)
        {
            warnings.Add("No source that Windows records was selected. Pass --sources meetings,dictations.");
        }

        var empty = new LibraryHistoryPacket { From = from, Until = until };
        LibraryHistoryPacket packet;
        if (!Exists(location, host))
        {
            warnings.Add("No muesli database exists at the resolved path.");
            packet = empty;
        }
        else
        {
            packet = kinds.Count == 0
                ? empty
                : Read(location, store => new LibraryHistoryReader(store).Sample(from, until, kinds, query));
        }

        return (new HistoryPacketPayload(packet), warnings);
    }

    /// <summary>
    /// A required timestamp that says which timezone it is in. A bare local time would mean a
    /// different interval on every machine, so it is refused rather than guessed at.
    /// </summary>
    private static DateTimeOffset Instant(CliArguments arguments, string option)
    {
        var text = arguments.Option(option) ?? throw CliException.Usage($"Missing required option '{option}'.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"T.*(?:Z|[+-][0-9]{2}:[0-9]{2})$"))
        {
            throw CliException.InvalidInput(
                "Timestamp must include a timezone.",
                $"Pass {option} as ISO 8601, such as 2026-12-01T09:00:00Z or 2026-12-01T09:00:00+05:30.");
        }

        return DateTimeOffset.TryParse(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var instant)
            ? instant
            : throw CliException.InvalidInput("Invalid ISO-8601 timestamp.");
    }

    /// <summary>
    /// A list over a library that does not exist yet is an empty list with a warning, as on macOS:
    /// "no history" is an answer, where a missing record asked for by id is an error.
    /// </summary>
    private static (object Data, IReadOnlyList<string> Warnings) List<T>(
        CliLibraryLocation location,
        CliHost host,
        Func<MuesliPersistenceStore, List<T>> read) =>
        Exists(location, host)
            ? (Read(location, read), [])
            : (new List<T>(), ["No muesli database exists at the resolved path."]);

    private static CliLibraryLocation RequireLibrary(CliLibraryLocation location, CliHost host) =>
        Exists(location, host)
            ? location
            : throw CliException.DatabaseUnavailable(
                "No muesli database exists at the resolved path.",
                "Launch Muesli once or pass --db-path/--support-dir to point at the correct data directory.");

    /// <summary>
    /// False only when the library is really not there. One that is there but cannot be looked at
    /// is an error, never an empty library.
    /// </summary>
    private static bool Exists(CliLibraryLocation location, CliHost host)
    {
        if (location.IsDefault && host.DefaultLibraryProblem() is { } notReady)
        {
            throw CliException.DatabaseUnavailable(notReady, "Open Muesli to sort this out, then run this command again.");
        }

        var exists = CliLibraryLocation.Probe(location.DatabasePath, host.ReadAttributes, out var problem);
        return problem is null
            ? exists
            : throw CliException.DatabaseUnavailable(
                problem,
                "Check the path and that this account may read it, or pass --db-path/--support-dir.");
    }

    private static T Read<T>(CliLibraryLocation location, Func<MuesliPersistenceStore, T> read)
    {
        try
        {
            // One snapshot per command: the app may commit between the queries a single answer
            // is built from, and the answer must still describe one state of the library.
            using var store = MuesliPersistenceStore.OpenReadOnly(location.DatabasePath);
            return store.ReadSnapshot(() => read(store));
        }
        catch (PersistenceSchemaException exception)
        {
            // Never migrated from here: only the app upgrades a library, and a newer library needs
            // a newer Muesli. Either way the message already says which.
            throw CliException.DatabaseUnavailable(exception.Message);
        }
        catch (UnsupportedDatabaseException exception)
        {
            throw CliException.DatabaseUnavailable(exception.Message);
        }
        catch (PersistenceException exception)
        {
            throw CliException.DatabaseUnavailable(
                exception.Message,
                "Launch Muesli once or pass --db-path/--support-dir to point at the correct data directory.");
        }
        catch (SqliteException exception)
        {
            throw CliException.DatabaseError(exception.Message);
        }
    }

    private static MeetingListRow MeetingRow(MuesliPersistenceStore store, MeetingRecord meeting)
    {
        // Notes are small; transcripts can be megabytes, so a list row infers "has a transcript"
        // from the stored word count instead of loading one per meeting.
        var generated = store.Meetings.ListNotes(meeting.Id)
            .FirstOrDefault(note => note.Kind == MeetingNoteKind.Generated)?.Content;
        return new MeetingListRow(meeting, generated, meeting.WordCount > 0, Template(store, meeting));
    }

    private static TemplateRecord? Template(MuesliPersistenceStore store, MeetingRecord meeting) =>
        string.IsNullOrWhiteSpace(meeting.TemplateName) ? null : store.Templates.FindByName(meeting.TemplateName);

    private static int Limit(CliArguments arguments)
    {
        var text = arguments.Option("--limit");
        if (text is null)
        {
            return DefaultLimit;
        }

        return int.TryParse(text, out var limit) && limit > 0
            ? limit
            : throw CliException.InvalidInput(
                "--limit must be greater than zero.",
                "Pass a positive integer such as --limit 10.");
    }

    private static string SingleId(CliArguments arguments, string noun) =>
        arguments.Positionals is [var id] && !string.IsNullOrWhiteSpace(id)
            ? id
            : throw CliException.Usage($"Pass exactly one {noun} ID.");

    private static void NoPositionals(CliArguments arguments)
    {
        if (arguments.Positionals.Count > 0)
        {
            throw CliException.Usage($"Unexpected argument '{arguments.Positionals[0]}'.");
        }
    }

    private static string HelpText() =>
        "muesli-cli: read local Muesli meetings and dictations as JSON.\n\n" +
        string.Join("\n", Commands.Select(command => $"  {command.Usage}\n      {command.Summary}")) +
        "\n\nThe library is chosen by --db-path, --support-dir, MUESLI_DB_PATH, MUESLI_SUPPORT_DIR,\n" +
        "then the default Muesli profile. Every command prints one JSON document on stdout.\n" +
        "Exit codes: 0 ok, 3 not found, 4 invalid input, 5 library unavailable, 6 library error, 64 usage.";
}
