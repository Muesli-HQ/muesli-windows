using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Cli;

/// <summary>
/// Which library a command reads. The order is the macOS muesli-cli's: an explicit database path,
/// an explicit support directory, the two environment variables, then the default profile.
/// On Windows the support directory is the library folder and the database is data\muesli.db
/// inside it.
/// </summary>
public sealed record CliLibraryLocation(string SupportDirectory, string DatabasePath)
{
    /// <summary>True when nothing named a library, so this is the one the app itself uses.</summary>
    public bool IsDefault { get; init; }

    public const string DatabasePathVariable = "MUESLI_DB_PATH";
    public const string SupportDirectoryVariable = "MUESLI_SUPPORT_DIR";

    /// <summary>
    /// Whether a database file is there. <paramref name="problem"/> is set when that cannot be
    /// answered with a plain yes or no: the path is a folder, or it cannot be looked at (access
    /// denied, for example). <see cref="File.Exists(string)"/> would report those as "missing", and
    /// a library that is present but unreadable must not look like an empty one.
    /// </summary>
    public static bool Probe(string databasePath, Func<string, FileAttributes> readAttributes, out string? problem)
    {
        problem = null;
        try
        {
            if (readAttributes(databasePath).HasFlag(FileAttributes.Directory))
            {
                problem = $"'{databasePath}' is a folder, not a database file.";
                return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            problem = $"The database at '{databasePath}' cannot be read: {exception.Message}";
            return false;
        }
    }

    public static CliLibraryLocation Resolve(CliArguments arguments, CliHost host)
    {
        // --profile-root is the app's own spelling of the same thing; accepting it here keeps one
        // command line valid for both executables.
        var supportOption = Explicit(arguments, "--support-dir") ?? Explicit(arguments, "--profile-root");
        if (Explicit(arguments, "--db-path") is { } databaseOption)
        {
            return FromDatabase(databaseOption, supportOption);
        }

        if (supportOption is not null)
        {
            return FromSupportDirectory(supportOption);
        }

        var supportVariable = NonEmpty(host.Environment(SupportDirectoryVariable));
        if (NonEmpty(host.Environment(DatabasePathVariable)) is { } databaseVariable)
        {
            return FromDatabase(databaseVariable, supportVariable);
        }

        return supportVariable is not null
            ? FromSupportDirectory(supportVariable)
            : FromSupportDirectory(host.DefaultLibraryDirectory()) with { IsDefault = true };
    }

    private static CliLibraryLocation FromSupportDirectory(string supportDirectory)
    {
        var root = FullPath(supportDirectory);
        return new CliLibraryLocation(root, PersistencePaths.DatabasePathFor(Path.Combine(root, "data")));
    }

    private static CliLibraryLocation FromDatabase(string databasePath, string? supportDirectory)
    {
        var database = FullPath(databasePath);
        if (supportDirectory is not null)
        {
            return new CliLibraryLocation(FullPath(supportDirectory), database);
        }

        // <profile>\data\muesli.db is the app's layout; a database anywhere else is its own root.
        var parent = Path.GetDirectoryName(database) ?? database;
        var isProfileLayout = string.Equals(Path.GetFileName(parent), "data", StringComparison.OrdinalIgnoreCase);
        return new CliLibraryLocation(isProfileLayout ? Path.GetDirectoryName(parent) ?? parent : parent, database);
    }

    private static string FullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw CliException.InvalidInput($"'{path}' is not a valid path.");
        }
    }

    /// <summary>
    /// An unset or empty environment variable means "not given". An option given with an empty
    /// value is a mistake (a script expanding an unset variable, usually) and must not fall
    /// through to another library.
    /// </summary>
    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Explicit(CliArguments arguments, string option) =>
        arguments.Option(option) is not { } value ? null
        : !string.IsNullOrWhiteSpace(value) ? value
        : throw CliException.InvalidInput(
            $"{option} was given an empty value.",
            $"Pass a path after {option}, or leave the option out to use the default library.");
}
