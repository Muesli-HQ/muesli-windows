using System.Reflection;
using Muesli.Windows.Core.Profiles;

namespace Muesli.Windows.Cli;

/// <summary>
/// Everything the command line tool takes from the process it runs in, gathered in one place so
/// tests can run commands against a temporary library without touching a real profile.
/// </summary>
public sealed record CliHost
{
    /// <summary>Looks up an environment variable; null when unset.</summary>
    public required Func<string, string?> Environment { get; init; }

    /// <summary>The profile root used when neither an option nor a variable names one.</summary>
    public required Func<string> DefaultProfileRoot { get; init; }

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

        // The app's own rule: a development slot's package identity selects that slot's profile,
        // and everything else is the production profile.
        DefaultProfileRoot = () => MuesliProfilePaths.Current().RootDirectory,
        Now = () => DateTimeOffset.UtcNow,
        ExecutablePath = System.Environment.ProcessPath ?? "",
        AppVersion = typeof(CliHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? ""
    };
}
