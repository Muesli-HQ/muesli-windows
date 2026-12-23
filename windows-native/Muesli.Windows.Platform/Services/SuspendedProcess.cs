using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Muesli.Windows.Services;

/// <summary>
/// Creates the process with its only thread suspended. No executable code can run until the raw
/// process handle has been assigned to the kill-on-close job and ResumeThread succeeds.
/// </summary>
internal sealed class SuspendedProcess : IDisposable
{
    private SuspendedProcess(
        Process process,
        StreamWriter standardInput,
        StreamReader standardOutput,
        StreamReader standardError)
    {
        Process = process;
        StandardInput = standardInput;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    public Process Process { get; }
    public StreamWriter StandardInput { get; }
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }

    /// <param name="commandLine">The full command line, program name included. Null runs the program without arguments.</param>
    /// <param name="environment">Everything the program sees. Null passes on Muesli's own environment.</param>
    public static SuspendedProcess Start(string executablePath, WindowsKillOnCloseJob job, string? commandLine = null,
        string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var environmentBlock = IntPtr.Zero;
        SafeFileHandle? childStdinRead = null;
        SafeFileHandle? parentStdinWrite = null;
        SafeFileHandle? parentStdoutRead = null;
        SafeFileHandle? childStdoutWrite = null;
        SafeFileHandle? parentStderrRead = null;
        SafeFileHandle? childStderrWrite = null;
        SafeKernelHandle? processHandle = null;
        SafeKernelHandle? threadHandle = null;
        Process? process = null;
        StreamWriter? input = null;
        StreamReader? output = null;
        StreamReader? error = null;
        var created = false;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr inheritedHandleList = IntPtr.Zero;

        try
        {
            CreatePipePair(out childStdinRead, out parentStdinWrite, parentHandleIsRead: false);
            CreatePipePair(out parentStdoutRead, out childStdoutWrite, parentHandleIsRead: true);
            CreatePipePair(out parentStderrRead, out childStderrWrite, parentHandleIsRead: true);

            nuint attributeListSize = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
            if (attributeListSize == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            attributeList = Marshal.AllocHGlobal(checked((int)attributeListSize));
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            inheritedHandleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(inheritedHandleList, 0, childStdinRead.DangerousGetHandle());
            Marshal.WriteIntPtr(inheritedHandleList, IntPtr.Size, childStdoutWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(inheritedHandleList, IntPtr.Size * 2, childStderrWrite.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    ProcThreadAttributeHandleList,
                    inheritedHandleList,
                    (nuint)(IntPtr.Size * 3),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (environment is not null) environmentBlock = Marshal.StringToHGlobalUni(EnvironmentBlock(environment));
            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StandardInput = childStdinRead.DangerousGetHandle(),
                    StandardOutput = childStdoutWrite.DangerousGetHandle(),
                    StandardError = childStderrWrite.DangerousGetHandle()
                },
                AttributeList = attributeList
            };

            if (!CreateProcess(
                    executablePath,
                    commandLine is null ? null : [.. commandLine, '\0'],
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles: true,
                    CreateSuspended | CreateNoWindow | ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    environmentBlock,
                    workingDirectory ?? Path.GetDirectoryName(executablePath),
                    ref startup,
                    out var processInformation))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            created = true;
            processHandle = new SafeKernelHandle(processInformation.Process, ownsHandle: true);
            threadHandle = new SafeKernelHandle(processInformation.Thread, ownsHandle: true);
            childStdinRead.Dispose();
            childStdinRead = null;
            childStdoutWrite.Dispose();
            childStdoutWrite = null;
            childStderrWrite.Dispose();
            childStderrWrite = null;

            job.Assign(processInformation.Process);
            process = Process.GetProcessById(unchecked((int)processInformation.ProcessId));

            input = new StreamWriter(
                new FileStream(parentStdinWrite, FileAccess.Write, 4096, isAsync: false),
                new UTF8Encoding(false));
            parentStdinWrite = null;
            output = new StreamReader(
                new FileStream(parentStdoutRead, FileAccess.Read, 4096, isAsync: false),
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            parentStdoutRead = null;
            error = new StreamReader(
                new FileStream(parentStderrRead, FileAccess.Read, 4096, isAsync: false),
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            parentStderrRead = null;

            if (ResumeThread(processInformation.Thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var result = new SuspendedProcess(process, input, output, error);
            process = null;
            input = null;
            output = null;
            error = null;
            return result;
        }
        catch
        {
            if (created && processHandle is not null && !processHandle.IsInvalid)
            {
                try { TerminateProcess(processHandle.DangerousGetHandle(), 1); } catch { }
            }
            throw;
        }
        finally
        {
            input?.Dispose();
            output?.Dispose();
            error?.Dispose();
            process?.Dispose();
            childStdinRead?.Dispose();
            parentStdinWrite?.Dispose();
            parentStdoutRead?.Dispose();
            childStdoutWrite?.Dispose();
            parentStderrRead?.Dispose();
            childStderrWrite?.Dispose();
            threadHandle?.Dispose();
            processHandle?.Dispose();
            if (attributeList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributeList);
                Marshal.FreeHGlobal(attributeList);
            }
            if (inheritedHandleList != IntPtr.Zero) Marshal.FreeHGlobal(inheritedHandleList);
            if (environmentBlock != IntPtr.Zero) Marshal.FreeHGlobal(environmentBlock);
        }
    }

    /// <summary>NAME=value entries in the order Windows expects, each ended by a null, with one more at the end.</summary>
    private static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.Contains('=') || name.Contains('\0') || value.Contains('\0')) throw new ArgumentException("An environment variable is not valid.");
            block.Append(name).Append('=').Append(value).Append('\0');
        }
        // An empty block still needs two nulls; the string itself adds one.
        return block.Append(environment.Count == 0 ? "\0\0" : "\0").ToString();
    }

    public void CloseRedirectedStreams()
    {
        try { StandardInput.Close(); } catch { }
        try { StandardOutput.Close(); } catch { }
        try { StandardError.Close(); } catch { }
    }

    public void Dispose()
    {
        CloseRedirectedStreams();
        Process.Dispose();
    }

    private static void CreatePipePair(
        out SafeFileHandle parentOrChildRead,
        out SafeFileHandle childOrParentWrite,
        bool parentHandleIsRead)
    {
        var security = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true
        };
        if (!CreatePipe(out var read, out var write, ref security, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        parentOrChildRead = read;
        childOrParentWrite = write;
        var parentHandle = parentHandleIsRead ? read : write;
        if (!SetHandleInformation(parentHandle, HandleFlagInherit, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private const uint StartfUseStdHandles = 0x00000100;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint HandleFlagInherit = 0x00000001;
    private static readonly IntPtr ProcThreadAttributeHandleList = new(0x00020002);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Count;
        public IntPtr Reserved2;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeKernelHandle(IntPtr handle, bool ownsHandle) : base(ownsHandle) => SetHandle(handle);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string applicationName,
        char[]? commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr attributeList,
        int attributeCount,
        uint flags,
        ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr attributeList,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        nuint size,
        IntPtr previousValue,
        IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(
        out SafeFileHandle readPipe,
        out SafeFileHandle writePipe,
        ref SecurityAttributes pipeAttributes,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
