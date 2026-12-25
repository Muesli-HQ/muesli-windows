using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Muesli.Windows.Services;

public sealed class GpuDeviceLostException(string modelName, Exception inner)
    : Exception($"The graphics driver was reset, so {modelName} can't use the graphics card until muesli restarts.", inner)
{
    public string ModelName { get; } = modelName;
}

public sealed class GpuResultLostException() : Exception("The graphics driver was reset during recognition.");

public sealed partial class GpuDeviceHealth(Func<int> probe)
{
    private const int Healthy = 0;
    private const int OutOfMemory = 2;
    private const int DriverDeinitialized = 4;
    private const int DevicesUnavailable = 46;
    private const int NoDevice = 100;
    private const int InvalidDevice = 101;
    private const int InvalidContext = 201;
    private const int InvalidResourceHandle = 400;
    private const int IllegalAddress = 700;
    private const int LaunchTimedOut = 702;
    private const int ContextDestroyed = 709;
    private const int LaunchFailed = 719;
    private const int UnknownAfterDriverReset = 999;
    private const string RuntimeLibrary = "cudart64_12.dll";
    private const int ProbeBytes = 4096;

    private static readonly HashSet<int> LostDeviceCodes =
    [
        DriverDeinitialized, DevicesUnavailable, NoDevice, InvalidDevice, InvalidContext, InvalidResourceHandle,
        IllegalAddress, LaunchTimedOut, ContextDestroyed, LaunchFailed, UnknownAfterDriverReset
    ];

    private readonly object _gate = new();
    private readonly List<IDisposable> _abandonedSessions = [];
    private volatile bool _isLost;
    private bool _slowdownShown;
    private int _uses;
    private int _waitingLoads;
    private bool _isLoading;

    public static GpuDeviceHealth Shared { get; } = new(ProbeCard);

    public bool IsLost => _isLost;

    internal int AbandonedSessions
    {
        get { lock (_gate) return _abandonedSessions.Count; }
    }

    public bool CheckLost(Exception? failure = null)
    {
        if (!_isLost && (NamesLostDevice(failure) || probe() is not (Healthy or OutOfMemory))) _isLost = true;
        return _isLost;
    }

    public void ThrowIfLost(bool ranOnGpu)
    {
        if (ranOnGpu && CheckLost()) throw new GpuResultLostException();
    }

    public void Release(IDisposable? session, bool ranOnGpu)
    {
        if (session is null) return;
        if (!ranOnGpu || !CheckLost())
        {
            session.Dispose();
            return;
        }

        lock (_gate) _abandonedSessions.Add(session);
    }

    public IDisposable? Use(bool onGpu)
    {
        if (!onGpu) return null;
        lock (_gate)
        {
            while (_waitingLoads > 0 && !_isLoading) Monitor.Wait(_gate);
            _uses++;
        }

        return new CardUse(this, isLoad: false);
    }

    public IDisposable? UseToLoad(bool onGpu)
    {
        if (!onGpu) return null;
        lock (_gate)
        {
            _waitingLoads++;
            while (_uses > 0) Monitor.Wait(_gate);
            _waitingLoads--;
            _uses++;
            _isLoading = true;
            Monitor.PulseAll(_gate);
        }

        var use = new CardUse(this, isLoad: true);
        if (!CheckLost()) return use;
        use.Dispose();
        throw new InvalidOperationException("The graphics driver was reset.");
    }

    private void EndUse(bool isLoad)
    {
        lock (_gate)
        {
            _uses--;
            if (isLoad) _isLoading = false;
            Monitor.PulseAll(_gate);
        }
    }

    private sealed class CardUse(GpuDeviceHealth health, bool isLoad) : IDisposable
    {
        public void Dispose() => health.EndUse(isLoad);
    }

    public bool TakeSlowdownNotice()
    {
        lock (_gate)
        {
            if (!_isLost || _slowdownShown) return false;
            return _slowdownShown = true;
        }
    }

    internal static bool NamesLostDevice(Exception? failure)
    {
        for (var current = failure; current is not null; current = current.InnerException)
        {
            if (current is GpuDeviceLostException || CudaErrorCode(current.Message) is { } code && LostDeviceCodes.Contains(code)) return true;
        }

        return false;
    }

    private static int? CudaErrorCode(string message) =>
        CudaFailure().Match(message) is { Success: true } match && int.TryParse(match.Groups[1].Value, out var code) ? code : null;

    private static int ProbeCard()
    {
        if (GetModuleHandle(RuntimeLibrary) == 0) return Healthy;
        var status = cudaDeviceSynchronize();
        if (status == Healthy) status = cudaMallocHost(out var memory, ProbeBytes) is var allocated and not Healthy ? allocated : cudaFreeHost(memory);
        return status;
    }

    [GeneratedRegex(@"CUDA failure (\d+)")]
    private static partial Regex CudaFailure();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string moduleName);

    [DllImport(RuntimeLibrary)]
    private static extern int cudaDeviceSynchronize();

    [DllImport(RuntimeLibrary)]
    private static extern int cudaMallocHost(out nint memory, nuint bytes);

    [DllImport(RuntimeLibrary)]
    private static extern int cudaFreeHost(nint memory);
}
