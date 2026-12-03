namespace Muesli.Windows.Cli;

/// <summary>A failure the caller is told about through the failure envelope and the exit code.</summary>
public sealed class CliException : Exception
{
    private CliException(string code, int exitCode, string message, string? fix)
        : base(message)
    {
        Code = code;
        ExitCode = exitCode;
        Fix = fix;
    }

    public string Code { get; }
    public int ExitCode { get; }
    public string? Fix { get; }

    // The codes and exit numbers are the macOS muesli-cli's, so one agent skill reads both.
    public static CliException Usage(string message) =>
        new("usage_error", CliExitCodes.Usage, message, "Run `muesli-cli spec` for valid usage.");

    public static CliException InvalidInput(string message, string? fix = null) =>
        new("invalid_input", CliExitCodes.InvalidInput, message, fix);

    public static CliException NotFound(string message, string? fix = null) =>
        new("not_found", CliExitCodes.NotFound, message, fix);

    public static CliException DatabaseUnavailable(string message, string? fix = null) =>
        new("database_unavailable", CliExitCodes.DatabaseUnavailable, message, fix);

    public static CliException DatabaseError(string message, string? fix = null) =>
        new("database_error", CliExitCodes.DatabaseError, message, fix);
}

public static class CliExitCodes
{
    public const int Success = 0;
    public const int NotFound = 3;
    public const int InvalidInput = 4;
    public const int DatabaseUnavailable = 5;
    public const int DatabaseError = 6;
    public const int Usage = 64;
}

/// <summary>
/// The arguments after the command words, split into positionals and <c>--name value</c> /
/// <c>--name=value</c> options. Anything a command did not declare is a usage error, so a typo
/// never silently becomes a default.
/// </summary>
public sealed class CliArguments
{
    /// <summary>Accepted by every command that reads the library.</summary>
    public static readonly string[] LibraryOptions = ["--db-path", "--support-dir", "--profile-root"];

    private readonly Dictionary<string, string> _options;

    private CliArguments(List<string> positionals, Dictionary<string, string> options)
    {
        Positionals = positionals;
        _options = options;
    }

    public IReadOnlyList<string> Positionals { get; }

    public string? Option(string name) => _options.GetValueOrDefault(name);

    public static CliArguments Parse(IEnumerable<string> arguments, IReadOnlyCollection<string> valueOptions)
    {
        var positionals = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        using var enumerator = arguments.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var argument = enumerator.Current;
            if (!argument.StartsWith("--", StringComparison.Ordinal) || argument.Length == 2)
            {
                positionals.Add(argument);
                continue;
            }

            var separator = argument.IndexOf('=');
            var name = separator < 0 ? argument : argument[..separator];
            if (!valueOptions.Contains(name))
            {
                throw CliException.Usage($"Unknown option '{name}'.");
            }

            string value;
            if (separator >= 0)
            {
                value = argument[(separator + 1)..];
            }
            else if (enumerator.MoveNext())
            {
                value = enumerator.Current;
            }
            else
            {
                throw CliException.Usage($"Missing value for '{name}'.");
            }

            if (!options.TryAdd(name, value))
            {
                throw CliException.Usage($"Option '{name}' was given more than once.");
            }
        }

        return new CliArguments(positionals, options);
    }
}
