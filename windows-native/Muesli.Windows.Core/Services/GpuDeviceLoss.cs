using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed class GpuDeviceLostException(string modelName, Exception inner)
    : Exception($"The graphics driver was reset, so {modelName} can't use the graphics card until Muesli restarts.", inner)
{
    public string ModelName { get; } = modelName;
}

public static partial class GpuDeviceLoss
{
    private const int DriverDeinitialized = 4;
    private const int DevicesUnavailable = 46;
    private const int NoDevice = 100;
    private const int InvalidDevice = 101;
    private const int InvalidContext = 201;
    private const int InvalidResourceHandle = 400;
    private const int LaunchTimedOut = 702;
    private const int ContextDestroyed = 709;
    private const int LaunchFailed = 719;
    private const int UnknownAfterDriverReset = 999;

    private static readonly HashSet<int> LostDeviceCodes =
    [
        DriverDeinitialized, DevicesUnavailable, NoDevice, InvalidDevice, InvalidContext, InvalidResourceHandle,
        LaunchTimedOut, ContextDestroyed, LaunchFailed, UnknownAfterDriverReset
    ];

    public static bool IsLoss(Exception exception, bool ranOnGpu)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is GpuDeviceLostException || CudaErrorCode(current.Message) is { } code && LostDeviceCodes.Contains(code)) return true;
            if (ranOnGpu && current is SEHException) return true;
        }

        return false;
    }

    internal static int? CudaErrorCode(string message) =>
        CudaFailure().Match(message) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var code) ? code : null;

    [GeneratedRegex(@"CUDA failure (\d+)")]
    private static partial Regex CudaFailure();
}
