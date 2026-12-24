using System.Diagnostics;

namespace Muesli.Windows.Services;

internal sealed class MeetingAppFollower
{
    private readonly Func<int, string?> _nameOf;
    private readonly Func<string, IReadOnlyList<int>> _processesNamed;
    private readonly string? _appName;

    public MeetingAppFollower(int processId)
        : this(processId, ProcessName, ProcessesNamed)
    {
    }

    internal MeetingAppFollower(
        int processId,
        Func<int, string?> nameOf,
        Func<string, IReadOnlyList<int>> processesNamed)
    {
        _nameOf = nameOf;
        _processesNamed = processesNamed;
        CurrentProcessId = processId;
        _appName = nameOf(processId);
    }

    public int CurrentProcessId { get; private set; }

    public int? RestartedProcessId()
    {
        if (_appName is null || string.Equals(_nameOf(CurrentProcessId), _appName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var candidates = _processesNamed(_appName);
        if (candidates.Count == 0)
        {
            return null;
        }
        CurrentProcessId = candidates[0];
        return CurrentProcessId;
    }

    private static string? ProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited ? null : process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<int> ProcessesNamed(string name)
    {
        var found = new List<(int Id, DateTime StartedAt)>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    found.Add((process.Id, process.StartTime));
                }
                catch
                {
                }
            }
        }
        return found.OrderBy(process => process.StartedAt).Select(process => process.Id).ToList();
    }
}
