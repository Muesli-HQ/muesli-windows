using System.Runtime.InteropServices;
using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class GpuDeviceLossTests
{
    private const string DriverResetMessage =
        "[ErrorCode:Fail] CUDA failure 999: unknown error ; GPU=0 ; hostname=PC ; file=gpu_data_transfer.cc ; line=92 ; expr=cudaMemcpyAsync(...);";

    [Theory]
    [InlineData(999, true)]
    [InlineData(46, true)]
    [InlineData(702, true)]
    [InlineData(2, false)]
    [InlineData(700, false)]
    public void OnlyLostDeviceCodesCount(int code, bool lost) =>
        Assert.Equal(lost, GpuDeviceLoss.IsLoss(new Exception($"CUDA failure {code}: message"), ranOnGpu: true));

    [Fact]
    public void LossIsFoundInsideWrappedInitializationErrors() =>
        Assert.True(GpuDeviceLoss.IsLoss(
            new InvalidOperationException("Cohere could not initialize on cuda.", new Exception(DriverResetMessage)), ranOnGpu: false));

    [Fact]
    public void NativeFaultsCountOnlyOnTheGraphicsCard()
    {
        Assert.True(GpuDeviceLoss.IsLoss(new SEHException(), ranOnGpu: true));
        Assert.False(GpuDeviceLoss.IsLoss(new SEHException(), ranOnGpu: false));
        Assert.False(GpuDeviceLoss.IsLoss(new InvalidOperationException("No speech"), ranOnGpu: true));
    }

    [Fact]
    public async Task LostDeviceReloadsTheModelOnceAndReturnsTheTranscript()
    {
        var session = new LosingSession(failures: 1);
        using var client = Client(session);

        var result = await client.TranscribeAsync([]);

        Assert.Equal("recovered", result.Text);
        Assert.Equal(1, session.Unloads);
        Assert.Equal(2, session.Attempts);
    }

    [Fact]
    public async Task DeviceThatStaysLostEndsWithAPlainMessageAndAnUnloadedModel()
    {
        var session = new LosingSession(failures: int.MaxValue);
        using var client = Client(session);

        var failure = await Assert.ThrowsAsync<GpuDeviceLostException>(() => client.TranscribeAsync([]));

        Assert.DoesNotContain("CUDA", failure.Message);
        Assert.Contains("graphics driver was reset", failure.Message);
        Assert.Contains("until Muesli restarts", failure.Message);
        Assert.Equal(2, session.Attempts);
        Assert.Equal(2, session.Unloads);
    }

    [Fact]
    public async Task KnownLostDeviceGetsOneFreshAttemptPerDictationAndCanComeBack()
    {
        var session = new LosingSession(failures: 3);
        using var client = Client(session);

        await Assert.ThrowsAsync<GpuDeviceLostException>(() => client.TranscribeAsync([]));
        await Assert.ThrowsAsync<GpuDeviceLostException>(() => client.TranscribeAsync([]));
        Assert.Equal(3, session.Attempts);

        Assert.Equal("recovered", (await client.TranscribeAsync([])).Text);
        Assert.Equal(4, session.Attempts);
    }

    [Fact]
    public async Task OtherFailuresAreNotRetried()
    {
        var session = new LosingSession(failures: 1, new InvalidOperationException("bad audio"));
        using var client = Client(session);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.TranscribeAsync([]));

        Assert.Equal(1, session.Attempts);
        Assert.Equal(0, session.Unloads);
    }

    [Fact]
    public async Task TheSelectedModelNeverChanges()
    {
        var session = new LosingSession(failures: int.MaxValue);
        using var client = Client(session);
        var before = client.ModelId;

        await Assert.ThrowsAsync<GpuDeviceLostException>(() => client.TranscribeAsync([]));

        Assert.Equal(before, client.ModelId);
    }

    private static NativeTranscriptionClient Client(LosingSession session) => new(
        TranscriptionModelCatalog.GetRequired("cohere-nano-fp16"), new Factory(session), _ => true, (_, _) => { });

    private sealed class Factory(LosingSession session) : ITranscriptionModelSessionFactory
    {
        public ITranscriptionModelSession Create(TranscriptionModelDefinition model) => session;
    }

    private sealed class LosingSession(int failures, Exception? failure = null) : ITranscriptionModelSession
    {
        public int Attempts { get; private set; }
        public int Unloads { get; private set; }
        public bool RunsOnGpu => true;

        public Task UnloadAsync()
        {
            Unloads++;
            return Task.CompletedTask;
        }

        public Task<ModelOperationResult> InitializeAsync() => Task.FromResult(new ModelOperationResult("ready", ""));

        public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes) => ++Attempts <= failures
            ? Task.FromException<TranscriptionResult>(failure ?? new Exception(DriverResetMessage))
            : Task.FromResult(new TranscriptionResult("recovered"));

        public Task<TranscriptionResult> TranscribeFileAsync(
            string title,
            string filePath,
            IProgress<TranscriptionProgress>? progress = null,
            CancellationToken cancellationToken = default) => TranscribeAsync([]);

        public void Dispose() { }
    }
}
