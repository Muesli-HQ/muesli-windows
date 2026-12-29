using System.Reflection;
using Muesli.Windows.Core.Profiles;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Cli;

/// <summary>
/// Everything the command line tool takes from the process it runs in, gathered in one place so
/// tests can run commands against a temporary library without touching a real profile.
/// </summary>
public sealed record CliHost
{
    /// <summary>Looks up an environment variable; null when unset.</summary>
    public required Func<string, string?> Environment { get; init; }

    /// <summary>The library folder used when neither an option nor a variable names one.</summary>
    public required Func<string> DefaultLibraryDirectory { get; init; }

    /// <summary>
    /// Why the default library cannot be read although the user may have one: its marker is damaged, for
    /// example. Null when there is nothing to report. Saying so matters, because the same state would
    /// otherwise look like a library with no history.
    /// </summary>
    public Func<string?> DefaultLibraryProblem { get; init; } = () => null;

    public required Func<DateTimeOffset> Now { get; init; }

    /// <summary>
    /// Reads a path's attributes, throwing as <see cref="File.GetAttributes(string)"/> does. It is
    /// how the tool tells a missing library from one it is not allowed to see.
    /// </summary>
    public Func<string, FileAttributes> ReadAttributes { get; init; } = File.GetAttributes;

    public required string ExecutablePath { get; init; }

    public required string AppVersion { get; init; }

    public static CliHost FromProcess() => new()
    {
        Environment = System.Environment.GetEnvironmentVariable,

        // The app's own rule: a development slot's package identity selects that slot's library,
        // and everything else is the installed one.
        DefaultLibraryDirectory = () => MuesliProfilePaths.Current().LibraryDirectory,
        DefaultLibraryProblem = () => ManagedLibrary.ReasonNotReadable(MuesliProfilePaths.Current()),
        Now = () => DateTimeOffset.UtcNow,
        ExecutablePath = System.Environment.ProcessPath ?? "",
        AppVersion = typeof(CliHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? ""
    };
}
