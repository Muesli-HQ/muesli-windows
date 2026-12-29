using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Core.Profiles;

/// <summary>
/// Where one Muesli profile keeps its files. There are two places, because they have different
/// lifetimes:
/// <list type="bullet">
/// <item><see cref="LibraryDirectory"/> holds what the user made: the history database, recordings and
/// recovery sessions. For an installed app it is a plain folder in the user's profile, outside AppData,
/// so Windows neither virtualizes it nor removes it with the package.</item>
/// <item><see cref="RootDirectory"/> holds what belongs to the installation: settings, logs, caches. It
/// is under AppData, which Windows manages for a packaged app and can clear on uninstall.</item>
/// </list>
/// An isolated profile (tests, previews) keeps both in the one folder it was given.
/// </summary>
public interface IMuesliProfilePaths
{
    string RootDirectory { get; }

    /// <summary>
    /// The library's folder. For an installed app it is looked up each time (see
    /// <see cref="LibraryLocation"/>) until <see cref="WithLibrary"/> settles the one that was opened.
    /// </summary>
    string LibraryDirectory { get; }

    /// <summary>
    /// The folder an installed app's library is in unless something else has that name, or null for an
    /// isolated profile, which is only ever the folder it was given.
    /// </summary>
    string? PreferredLibraryDirectory { get; }

    string DataDirectory { get; }
    string CaptureDirectory { get; }
    string LogDirectory { get; }
    string SettingsPath { get; }
    string OnboardingProgressPath { get; }

    /// <summary>The same profile with its library's folder settled, for as long as the app has it open.</summary>
    IMuesliProfilePaths WithLibrary(string libraryDirectory);
}

public sealed class MuesliProfilePaths : IMuesliProfilePaths
{
    private readonly string? _openedLibraryDirectory;

    private MuesliProfilePaths(string rootDirectory, string? preferredLibraryDirectory = null, string? openedLibraryDirectory = null)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        PreferredLibraryDirectory = preferredLibraryDirectory is null ? null : Path.GetFullPath(preferredLibraryDirectory);
        _openedLibraryDirectory = openedLibraryDirectory;
        LogDirectory = Path.Combine(RootDirectory, "logs");
        SettingsPath = Path.Combine(RootDirectory, "windows-settings.json");
        OnboardingProgressPath = Path.Combine(RootDirectory, "onboarding-progress.json");
    }

    public string RootDirectory { get; }
    public string? PreferredLibraryDirectory { get; }
    public string LibraryDirectory => _openedLibraryDirectory ??
        (PreferredLibraryDirectory is null ? RootDirectory : LibraryLocation.Find(PreferredLibraryDirectory).Directory);
    public string DataDirectory => Path.Combine(LibraryDirectory, LibraryFiles.DataFolder);
    public string CaptureDirectory => Path.Combine(LibraryDirectory, LibraryFiles.CapturesFolder);
    public string LogDirectory { get; }
    public string SettingsPath { get; }
    public string OnboardingProgressPath { get; }

    public IMuesliProfilePaths WithLibrary(string libraryDirectory) =>
        new MuesliProfilePaths(RootDirectory, PreferredLibraryDirectory, libraryDirectory);

    /// <summary>Settings and logs in %APPDATA%\muesli, the library in %USERPROFILE%\Muesli.</summary>
    public static MuesliProfilePaths Production() => Installed("muesli", "Muesli");

    /// <summary>A profile laid out like an installed app's, with explicit folders.</summary>
    internal static MuesliProfilePaths Managed(string stateDirectory, string preferredLibraryDirectory) =>
        new(stateDirectory, preferredLibraryDirectory);

    private static MuesliProfilePaths Installed(string stateName, string libraryName)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathRooted(home))
        {
            throw new InvalidOperationException(
                "The Windows user profile folder is unavailable, so Muesli cannot locate its library.");
        }

        return Managed(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), stateName),
            Path.Combine(home, libraryName));
    }

    /// <summary>
    /// Resolves the profile selected for this process. WinUI preview and qualification runs set
    /// MUESLI_PROFILE_ROOT to an isolated directory; an unset value selects the installed app's
    /// profile. Packaged launches activated by AUMID
    /// cannot inherit that variable, so the same isolated root is also accepted as
    /// <c>--profile-root &lt;path&gt;</c> (or <c>--profile-root=&lt;path&gt;</c>) on the command line.
    /// </summary>
    public static MuesliProfilePaths Current()
    {
        var overrideRoot = Environment.GetEnvironmentVariable("MUESLI_PROFILE_ROOT");
        if (string.IsNullOrWhiteSpace(overrideRoot))
            overrideRoot = ResolveCommandLineProfileRoot();
        if (!string.IsNullOrWhiteSpace(overrideRoot)) return Isolated(overrideRoot);

        // A development slot never opens the production library: it would contend for the
        // profile lease and the history database with the build it runs beside. It has the same
        // two-folder layout under its own name, so what a slot does with its library is what the
        // installed app does with the real one.
        return MuesliDevSlot.Current is { } slot ? Installed(slot, slot) : Production();
    }

    private static string? ResolveCommandLineProfileRoot()
    {
        var arguments = Environment.GetCommandLineArgs();
        for (var index = 1; index < arguments.Length; index++)
        {
            var argument = arguments[index];
            const string prefix = "--profile-root=";
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return argument[prefix.Length..];
            if (string.Equals(argument, "--profile-root", StringComparison.OrdinalIgnoreCase) &&
                index + 1 < arguments.Length)
                return arguments[index + 1];
        }

        return null;
    }

    public static MuesliProfilePaths Isolated(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        var fullPath = Path.GetFullPath(rootDirectory);
        var pathRoot = Path.GetPathRoot(fullPath);
        if (string.Equals(
                fullPath.TrimEnd(Path.DirectorySeparatorChar),
                pathRoot?.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("An isolated profile cannot use a drive root.", nameof(rootDirectory));
        }

        return new MuesliProfilePaths(fullPath);
    }
}

public interface IMuesliProfileLease : IDisposable
{
    string RootDirectory { get; }
}

public interface IMuesliProfileLeaseFactory
{
    IMuesliProfileLease? TryAcquire(IMuesliProfilePaths paths, TimeSpan timeout);
}
