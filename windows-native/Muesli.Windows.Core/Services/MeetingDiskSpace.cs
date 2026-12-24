using System.IO;

namespace Muesli.Windows.Services;

public static class MeetingDiskSpace
{
    public const long WarnBelowBytes = 2048L << 20;
    public const long ResumeWritingBytes = 300L << 20;
    private const int ErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int ErrorDiskFull = unchecked((int)0x80070070);

    public static long FreeBytes(string directory)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return long.MaxValue;
        }
    }

    public static bool IsDiskFull(Exception? exception) => exception switch
    {
        null => false,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsDiskFull),
        IOException { HResult: ErrorHandleDiskFull or ErrorDiskFull } => true,
        _ => IsDiskFull(exception.InnerException)
    };

    public static string? LowSpaceWarning(long freeBytes) => freeBytes >= WarnBelowBytes
        ? null
        : $"Only {freeBytes >> 20} MB is free on this drive. Free up space so the recording isn't cut short.";
}
