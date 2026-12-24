using System.Runtime.InteropServices;

namespace Muesli.Windows.Services;

public sealed record MeetingAppProcess(int Id, int ParentId, string Name);

public sealed class MeetingAppProcesses
{
    private const uint SnapshotProcesses = 0x2;
    private const int MaximumDepth = 16;
    private static readonly nint InvalidHandle = -1;
    private readonly IReadOnlyDictionary<int, MeetingAppProcess> _processes;

    public MeetingAppProcesses(IEnumerable<MeetingAppProcess> processes) =>
        _processes = processes.GroupBy(process => process.Id).ToDictionary(group => group.Key, group => group.First());

    public bool IsEmpty => _processes.Count == 0;

    public string? NameOf(int processId) => _processes.GetValueOrDefault(processId)?.Name;

    public bool BelongsTo(int processId, string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }
        var current = _processes.GetValueOrDefault(processId);
        for (var depth = 0; current is not null && depth < MaximumDepth; depth++)
        {
            if (current.Name.Equals(appName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            current = current.ParentId == 0 || current.ParentId == current.Id
                ? null
                : _processes.GetValueOrDefault(current.ParentId);
        }
        return false;
    }

    public static MeetingAppProcesses Snapshot()
    {
        var found = new List<MeetingAppProcess>();
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == InvalidHandle)
        {
            return new MeetingAppProcesses(found);
        }
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                found.Add(new MeetingAppProcess((int)entry.ProcessId, (int)entry.ParentProcessId, NameWithoutExtension(entry.ExecutableFile)));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return new MeetingAppProcesses(found);
    }

    private static string NameWithoutExtension(string executable) =>
        executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? executable[..^4] : executable;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExecutableFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
