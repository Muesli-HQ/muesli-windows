using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Cli;

/// <summary>
/// Which library a command reads. The order is the macOS muesli-cli's: an explicit database path,
/// an explicit support directory, the two environment variables, then the default profile.
/// On Windows the support directory is the profile root and the database is data\muesli.db
/// inside it.
/// </summary>
public sealed record CliLibraryLocation(string SupportDirectory, string DatabasePath)
{
    public const string DatabasePathVariable = "MUESLI_DB_PATH";
    public const string SupportDirectoryVariable = "MUESLI_SUPPORT_DIR";

    public bool DatabaseExists => File.Exists(DatabasePath);

    public static CliLibraryLocation Resolve(CliArguments arguments, CliHost host)
    {
        // --profile-root is the app's own spelling of the same thing; accepting it here keeps one
        // command line valid for both executables.
        var supportOption = NonEmpty(arguments.Option("--support-dir")) ?? NonEmpty(arguments.Option("--profile-root"));
        if (NonEmpty(arguments.Option("--db-path")) is { } databaseOption)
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

        return FromSupportDirectory(supportVariable ?? host.DefaultProfileRoot());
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

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
