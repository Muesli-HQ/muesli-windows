using System.Runtime.InteropServices;
using NAudio.Wave;

namespace Muesli.Windows.Tests;

public sealed class GpuDeviceLossTests
{
    private const int Second = 16_000;
    private const int LostDevice = 999;
    private const int OutOfMemory = 2;
    private const string DriverResetMessage =
        "[ErrorCode:Fail] CUDA failure 999: unknown error ; GPU=0 ; hostname=PC ; file=gpu_data_transfer.cc ; line=92 ; expr=cudaMemcpyAsync(...);";

    private readonly Card _card = new();
    private readonly GpuDeviceHealth _gpu;

    public GpuDeviceLossTests() => _gpu = new GpuDeviceHealth(() => _card.Status);

    [Theory]
    [InlineData(999, true)]
    [InlineData(46, true)]
    [InlineData(700, true)]
    [InlineData(702, true)]
    [InlineData(719, true)]
    [InlineData(OutOfMemory, false)]
    public void OnlyLostDeviceCodesCount(int code, bool lost) =>
        Assert.Equal(lost, GpuDeviceHealth.NamesLostDevice(new Exception($"CUDA failure {code}: message")));

    [Fact]
    public void LossIsFoundInsideWrappedInitializationErrors() =>
        Assert.True(_gpu.CheckLost(
            new InvalidOperationException("Cohere could not initialize on cuda.", new Exception(DriverResetMessage))));

    [Fact]
    public void ErrorsWithoutACodeAreDecidedByAskingTheCard()
    {
        var failure = new Exception("CUBLAS failure 13: CUBLAS_STATUS_EXECUTION_FAILED");
        Assert.False(_gpu.CheckLost(failure));
        Assert.False(_gpu.CheckLost(new SEHException()));

        _card.Status = OutOfMemory;
        Assert.False(_gpu.CheckLost(failure));

        _card.Status = LostDevice;
        Assert.True(_gpu.CheckLost(failure));
    }

    [Fact]
    public void ALostCardStaysLostUntilMuesliRestarts()
    {
        _card.Status = LostDevice;
        Assert.True(_gpu.CheckLost());
        _card.Status = 0;
        Assert.True(_gpu.CheckLost());
        Assert.True(_gpu.IsLost);
    }

    [Fact]
    public void AModelOnADeadCardIsNeverDisposed()
    {
        var healthy = new LoadedModel();
        _gpu.Release(healthy, ranOnGpu: true);
        Assert.True(healthy.Disposed);

        _card.Status = LostDevice;
        var dead = new LoadedModel();
        _gpu.Release(dead, ranOnGpu: true);
        Assert.False(dead.Disposed);
        Assert.Equal(1, _gpu.AbandonedSessions);

        var onProcessor = new LoadedModel();
        _gpu.Release(onProcessor, ranOnGpu: false);
        Assert.True(onProcessor.Disposed);
        Assert.Equal(1, _gpu.AbandonedSessions);
    }

    [Fact]
    public void TheSlowdownIsAnnouncedOnceAndOnlyAfterALoss()
    {
        Assert.False(_gpu.TakeSlowdownNotice());
        _card.Status = LostDevice;
        _gpu.CheckLost();
        Assert.True(_gpu.TakeSlowdownNotice());
        Assert.False(_gpu.TakeSlowdownNotice());
    }

    [Fact]
    public async Task ASecondModelStartsLoadingOnTheCardOnlyWhenTheFirstOneIsNotUsingIt()
    {
        var decode = _gpu.Use(onGpu: true)!;
        var load = Task.Run(() => _gpu.UseToLoad(onGpu: true)!);
        await Task.Delay(100);
        Assert.False(load.IsCompleted);

        decode.Dispose();
        var loading = await load.WaitAsync(TimeSpan.FromSeconds(5));

        _gpu.Use(onGpu: true)!.Dispose();
        var next = Task.Run(() => _gpu.UseToLoad(onGpu: true)!);
        await Task.Delay(100);
        Assert.False(next.IsCompleted);
        loading.Dispose();
        (await next.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task AWaitingModelGetsTheCardBeforeTheNextPieceOfALongTranscription()
    {
        var piece = _gpu.Use(onGpu: true)!;
        var load = Task.Run(() => _gpu.UseToLoad(onGpu: true)!);
        await Task.Delay(100);
        var nextPiece = Task.Run(() => _gpu.Use(onGpu: true)!);
        await Task.Delay(100);
        Assert.False(nextPiece.IsCompleted);

        piece.Dispose();

        (await load.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        (await nextPiece.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task ADecodeDoesNotWaitForAModelThatIsAlreadyLoading()
    {
        var loading = _gpu.UseToLoad(onGpu: true)!;
        var second = Task.Run(() => _gpu.UseToLoad(onGpu: true)!);
        await Task.Delay(100);

        var decode = await Task.Run(() => _gpu.Use(onGpu: true)!).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(second.IsCompleted);
        decode.Dispose();
        loading.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task AModelThatWaitedForALostCardDoesNotLoadOnIt()
    {
        var decode = _gpu.Use(onGpu: true)!;
        var load = Task.Run(() => _gpu.UseToLoad(onGpu: true));
        await Task.Delay(100);
        _card.Status = LostDevice;
        decode.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(() => load.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(_gpu.UseToLoad(onGpu: false));
        Assert.Null(_gpu.Use(onGpu: false));
    }

    [Theory]
    [InlineData(LossSymptom.EmptyText)]
    [InlineData(LossSymptom.CudaError)]
    [InlineData(LossSymptom.NativeFault)]
    [InlineData(LossSymptom.ErrorWithoutCode)]
    public async Task ADictationAfterALossWhileIdleIsTranscribedOnTheProcessor(LossSymptom symptom)
    {
        var sessions = new Sessions(_gpu, _card, symptom);
        using var client = Client(sessions);
        await client.InitializeAsync();
        Assert.Equal("on the card", (await client.TranscribeAsync([], timeWords: false)).Text);

        _card.Status = LostDevice;

        Assert.Equal("on the processor", (await client.TranscribeAsync([], timeWords: false)).Text);
        Assert.Equal("cohere-nano-fp16", client.ModelId);
        Assert.Equal(1, _gpu.AbandonedSessions);
        Assert.Equal(["cohere-nano-fp16"], sessions.Created);
    }

    [Fact]
    public async Task ALossDuringADecodeRepeatsThatDecodeOnTheProcessor()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.ErrorWithoutCode);
        using var client = Client(sessions);
        await client.InitializeAsync();
        sessions.Last.DuringDecode = () => _card.Status = LostDevice;

        Assert.Equal("on the processor", (await client.TranscribeAsync([], timeWords: false)).Text);
        Assert.Equal(2, sessions.Last.Decodes);
    }

    [Fact]
    public async Task ALostResultIsRepeatedEvenAfterAnotherUserMovedTheModelToTheProcessor()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.EmptyText);
        using var client = Client(sessions);
        await client.InitializeAsync();
        var session = sessions.Last;
        session.DuringDecode = () =>
        {
            if (!session.RunsOnGpu) return;
            _card.Status = LostDevice;
            Assert.True(_gpu.CheckLost());
            session.InitializeAsync();
            throw new GpuResultLostException();
        };

        Assert.Equal("on the processor", (await client.TranscribeAsync([], timeWords: false)).Text);
        Assert.Equal(2, session.Decodes);
    }

    [Fact]
    public async Task LaterDictationsStayOnTheProcessorWithoutAnotherRepeat()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.EmptyText);
        using var client = Client(sessions);
        await client.InitializeAsync();
        _card.Status = LostDevice;
        await client.TranscribeAsync([], timeWords: false);
        var decodes = sessions.Last.Decodes;
        _card.Status = 0;

        Assert.Equal("on the processor", (await client.TranscribeAsync([], timeWords: false)).Text);
        Assert.Equal("on the processor", (await client.TranscribeAsync([], timeWords: false)).Text);
        Assert.Equal(decodes + 2, sessions.Last.Decodes);
        Assert.Equal(1, _gpu.AbandonedSessions);
    }

    [Fact]
    public async Task ALiveTextPreviewSurvivesTheLossToo()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.NativeFault);
        using var client = Client(sessions);
        await client.InitializeAsync();
        _card.Status = LostDevice;

        Assert.Equal("on the processor", (await client.TranscribePreviewAsync(new float[Second], requiresWordTimings: false)).Text);
    }

    [Fact]
    public async Task AHandsFreeRecordingKeepsEveryPieceAcrossALoss()
    {
        using var directory = new TestDirectory();
        var recording = directory.File("recording.wav");
        using (var writer = new WaveFileWriter(recording, new WaveFormat(Second, 16, 1))) writer.Write(new byte[61 * Second * 2]);
        var sessions = new Sessions(_gpu, _card, LossSymptom.EmptyText);
        using var client = Client(sessions);
        await client.InitializeAsync();
        var pieces = 0;
        var rolling = new DictationRollingTranscriber(
            async wav =>
            {
                if (Interlocked.Increment(ref pieces) == 2) _card.Status = LostDevice;
                return await client.TranscribeAsync(wav, timeWords: false);
            },
            _ => throw new InvalidOperationException("Unexpected full-file decode"));
        for (long at = 0; at < 61 * Second; at += 160)
            rolling.Feed(null, new LivePcmSamplesEventArgs(LiveTranscriptChannel.Microphone, new float[160], at));

        var result = await rolling.FinishAsync(recording);

        Assert.Equal("on the card on the processor on the processor", result.Text);
    }

    [Fact]
    public async Task SwitchingDeletingAndQuittingAfterALossNeverDisposeTheDeadModel()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.EmptyText);
        var switched = Client(sessions);
        var deleted = Client(sessions);
        var quit = Client(sessions);
        foreach (var client in new[] { switched, deleted, quit }) await client.InitializeAsync();
        _card.Status = LostDevice;

        await switched.SwitchModelAsync("parakeet-v3");
        await deleted.ReleaseModelAsync("cohere-nano-fp16");
        quit.Dispose();

        Assert.Equal(3, _gpu.AbandonedSessions);
        Assert.All(sessions.Loaded, model => Assert.False(model.Disposed));
        Assert.Equal("on the processor", (await switched.TranscribeAsync([], timeWords: false)).Text);
        Assert.Equal("on the processor", (await deleted.TranscribeAsync([], timeWords: false)).Text);
        switched.Dispose();
        deleted.Dispose();
    }

    [Fact]
    public async Task AModelThatCannotRunOnTheProcessorAsksForARestartWithoutTechnicalText()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.CudaError) { RunsOnProcessor = false };
        using var client = Client(sessions);
        await client.InitializeAsync();
        _card.Status = LostDevice;

        var failure = await Assert.ThrowsAsync<GpuDeviceLostException>(() => client.TranscribeAsync([], timeWords: false));

        Assert.DoesNotContain("CUDA", failure.Message);
        Assert.Contains("graphics driver was reset", failure.Message);
        Assert.Contains("until muesli restarts", failure.Message);
        Assert.Equal("cohere-nano-fp16", client.ModelId);
    }

    [Fact]
    public async Task OtherFailuresAreNeitherRepeatedNorRenamed()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.CudaError);
        using var client = Client(sessions);
        await client.InitializeAsync();
        sessions.Last.DuringDecode = () => throw new InvalidOperationException("bad audio");

        Assert.Equal("bad audio", (await Assert.ThrowsAsync<InvalidOperationException>(() => client.TranscribeAsync([], timeWords: false))).Message);
        Assert.Equal(1, sessions.Last.Decodes);
        Assert.False(_gpu.IsLost);
    }

    [Fact]
    public async Task ADifferentFailureOnTheProcessorKeepsItsOwnReason()
    {
        var sessions = new Sessions(_gpu, _card, LossSymptom.EmptyText);
        using var client = Client(sessions);
        await client.InitializeAsync();
        sessions.Last.DuringDecode = () =>
        {
            if (_card.Status == LostDevice) throw new OutOfMemoryException();
            _card.Status = LostDevice;
        };

        await Assert.ThrowsAsync<OutOfMemoryException>(() => client.TranscribeAsync([], timeWords: false));
    }

    private NativeTranscriptionClient Client(Sessions sessions) => new(
        TranscriptionModelCatalog.GetRequired("cohere-nano-fp16"), sessions, _ => true, (_, _) => { }, _gpu);

    public enum LossSymptom { EmptyText, CudaError, NativeFault, ErrorWithoutCode }

    private sealed class Card
    {
        public int Status { get; set; }
    }

    private sealed class LoadedModel : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Sessions(GpuDeviceHealth gpu, Card card, LossSymptom symptom) : ITranscriptionModelSessionFactory
    {
        public List<string> Created { get; } = [];
        public List<LoadedModel> Loaded { get; } = [];
        public Session Last { get; private set; } = null!;
        public bool RunsOnProcessor { get; init; } = true;

        public ITranscriptionModelSession Create(TranscriptionModelDefinition model)
        {
            Created.Add(model.Id);
            return Last = new Session(this, gpu, card, symptom);
        }
    }

    private sealed class Session(Sessions owner, GpuDeviceHealth gpu, Card card, LossSymptom symptom) : ITranscriptionModelSession
    {
        private LoadedModel? _model;

        public Action? DuringDecode { get; set; }
        public int Decodes { get; private set; }
        public bool RunsOnGpu { get; private set; }

        public Task<ModelOperationResult> InitializeAsync()
        {
            Load();
            return Task.FromResult(new ModelOperationResult("ready", ""));
        }

        public Task<TranscriptionResult> TranscribeAsync(byte[] audioBytes, bool timeWords)
        {
            Load();
            Decodes++;
            DuringDecode?.Invoke();
            return Task.FromResult(new TranscriptionResult(Text()));
        }

        public Task<TranscriptionResult> TranscribeFileAsync(
            string title, string filePath, IProgress<TranscriptionProgress>? progress = null, CancellationToken cancellationToken = default,
            bool timeWords = true) => TranscribeAsync([], timeWords);

        public async Task<BufferedTranscriptionWindow> TranscribePreviewAsync(
            float[] samples, bool requiresWordTimings, CancellationToken cancellationToken) =>
            new((await TranscribeAsync([], requiresWordTimings)).Text, []);

        public void Dispose() => Drop();

        private string Text()
        {
            if (!RunsOnGpu) return "on the processor";
            if (card.Status == 0) return "on the card";
            return symptom switch
            {
                LossSymptom.CudaError => throw new Exception(DriverResetMessage),
                LossSymptom.NativeFault => throw new SEHException(),
                LossSymptom.ErrorWithoutCode => throw new Exception("CUBLAS failure 13: CUBLAS_STATUS_EXECUTION_FAILED"),
                _ => ""
            };
        }

        private void Load()
        {
            if (_model is not null && !(RunsOnGpu && gpu.IsLost)) return;
            Drop();
            RunsOnGpu = !gpu.CheckLost();
            if (!RunsOnGpu && !owner.RunsOnProcessor)
                throw new GpuDeviceLostException("Cohere Nano", new Exception(DriverResetMessage));
            _model = new LoadedModel();
            if (RunsOnGpu) owner.Loaded.Add(_model);
        }

        private void Drop()
        {
            gpu.Release(_model, RunsOnGpu);
            _model = null;
        }
    }
}
