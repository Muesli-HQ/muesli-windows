using System.ComponentModel;
using System.IO;
using System.Text;
using Muesli.Windows.Services.Mcp;

namespace Muesli.Windows.Services;

/// <summary>
/// Runs a local MCP server, or a command that lists them, inside a job that ends with it. Everything the program
/// starts ends too, including when Muesli itself is closed or crashes.
/// </summary>
public sealed class McpProcessLauncher : IMcpProcessLauncher
{
    public IMcpProcess Start(McpProcessStart start)
    {
        if (!CommandLookup.TryFind(start.Command, start.WorkingDirectory, start.Environment, out var path))
            throw new McpConnectionException("MCP executable unavailable. Import an absolute executable path.");
        if (!Directory.Exists(start.WorkingDirectory)) throw new McpConnectionException("The working directory of this MCP server does not exist.");
        // Launchers such as npx are batch files, which only cmd.exe can run.
        var batch = Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat";
        var shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var commandLine = batch ? BatchCommandLine(shell, path, start.Arguments) : CommandLine(path, start.Arguments);
        // Windows allows 32,767 characters, and cmd.exe 8,191.
        if (commandLine.Length >= (batch ? 8_191 : 32_767)) throw new McpConnectionException("The arguments of this MCP server are too long.");
        var job = WindowsKillOnCloseJob.Create();
        try { return new Running(SuspendedProcess.Start(batch ? shell : path, job, commandLine, start.WorkingDirectory, start.Environment), job); }
        catch (Exception error)
        {
            job.Dispose();
            if (error is Win32Exception or ArgumentException) throw new McpConnectionException("The MCP server command could not be started.");
            throw;
        }
    }

    /// <summary>Quoted so the program reads back exactly these arguments (the CommandLineToArgvW rules).</summary>
    internal static string CommandLine(string program, IReadOnlyList<string> arguments)
    {
        // The program's own name follows simpler rules, and a path cannot contain a quote.
        var line = new StringBuilder().Append('"').Append(program).Append('"');
        foreach (var argument in arguments) Quote(line.Append(' '), argument);
        return line.ToString();
    }

    /// <summary>
    /// cmd.exe reads the line once more before the batch file does. Every character it could act on is escaped, so
    /// an argument never becomes a second command and %NAME% stays as written.
    /// </summary>
    internal static string BatchCommandLine(string shell, string batch, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder();
        foreach (var item in new[] { batch }.Concat(arguments))
        {
            // Inside the batch file %* is read again, where a quote in an argument would expose what follows it.
            if (item.AsSpan().IndexOfAny("\r\n") >= 0 || item.Contains('"') && item.AsSpan().IndexOfAny("&|<>^%") >= 0)
                throw new McpConnectionException("An argument of this MCP server cannot be passed to a .cmd launcher. Use the program it starts instead.");
            var quoted = new StringBuilder();
            Quote(quoted, item);
            if (line.Length > 0) line.Append(' ');
            foreach (var character in quoted.ToString())
            {
                if ("()[]%!^\"`<>&|;, *?".Contains(character)) line.Append('^');
                line.Append(character);
            }
        }
        return $"\"{shell}\" /d /s /v:off /c \"{line}\"";
    }

    private static void Quote(StringBuilder line, string argument)
    {
        if (argument.Contains('\0')) throw new McpConnectionException("An argument of this MCP server is not valid.");
        line.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\') { backslashes++; continue; }
            // Backslashes count double only in front of a quote.
            line.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes).Append(character);
            backslashes = 0;
        }
        line.Append('\\', backslashes * 2).Append('"');
    }

    private sealed class Running : IMcpProcess
    {
        private readonly SuspendedProcess _process;
        private readonly WindowsKillOnCloseJob _job;
        private int _disposed;

        public Running(SuspendedProcess process, WindowsKillOnCloseJob job)
        {
            (_process, _job) = (process, job);
            // Read so the program never blocks on it, and dropped: diagnostics can contain credentials.
            _ = DrainAsync(process.StandardError.BaseStream);
        }

        public Stream Input => _process.StandardInput.BaseStream;
        public Stream Output => _process.StandardOutput.BaseStream;

        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            await _process.Process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return _process.Process.ExitCode;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // Closing the job ends every process in it, which also releases reads and writes on the pipes.
            _job.Dispose();
            _process.Dispose();
        }

        private static async Task DrainAsync(Stream stream)
        {
            try { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch { }
        }
    }
}
