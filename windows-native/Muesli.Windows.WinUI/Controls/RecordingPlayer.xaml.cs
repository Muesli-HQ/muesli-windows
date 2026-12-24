using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class RecordingPlayer : UserControl
{
    private const string PlayIcon = "\uF5B0";
    private const string PauseIcon = "\uF8AE";
    private const double WaveformFloor = 10 / 255d;
    private static readonly TimeSpan ClockInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan EndTolerance = TimeSpan.FromMilliseconds(100);
    private static RecordingPlayer? _playing;

    public static readonly DependencyProperty RecordingPathProperty = DependencyProperty.Register(
        nameof(RecordingPath), typeof(string), typeof(RecordingPlayer), new PropertyMetadata(null, (owner, _) => ((RecordingPlayer)owner).Reload()));

    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(
        nameof(DurationMs), typeof(int), typeof(RecordingPlayer), new PropertyMetadata(0, (owner, _) => ((RecordingPlayer)owner).ShowPosition()));

    private readonly DispatcherQueueTimer _clock;
    private MeetingRecordingPlaybackService? _playback;
    private CancellationTokenSource? _loading;
    private IReadOnlyList<double> _peaks = [];
    private TimeSpan _position;

    public RecordingPlayer()
    {
        InitializeComponent();
        _clock = DispatcherQueue.CreateTimer();
        _clock.Interval = ClockInterval;
        _clock.Tick += (_, _) => FollowPlayback();
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => Close();
    }

    public string? RecordingPath
    {
        get => (string?)GetValue(RecordingPathProperty);
        set => SetValue(RecordingPathProperty, value);
    }

    public int DurationMs
    {
        get => (int)GetValue(DurationMsProperty);
        set => SetValue(DurationMsProperty, value);
    }

    private TimeSpan Duration => _playback?.Duration ?? TimeSpan.FromMilliseconds(DurationMs);

    private async void Reload()
    {
        Close();
        _position = TimeSpan.Zero;
        ShowPosition();
        if (!IsLoaded || RecordingPath is not { Length: > 0 } path) return;
        if (!File.Exists(path))
        {
            ShowState(loading: false, failed: true);
            return;
        }

        ShowState(loading: true, failed: false);
        var loading = _loading = new CancellationTokenSource();
        try
        {
            var peaks = await WaveformPeakSampler.SampleAsync(path, loading.Token);
            if (loading.IsCancellationRequested) return;
            _peaks = peaks;
            Waveform.Peaks = Normalized(peaks);
            ShowState(loading: false, failed: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!loading.IsCancellationRequested) Fail(exception);
        }
    }

    private void Close()
    {
        _loading?.Cancel();
        _loading = null;
        _clock.Stop();
        if (ReferenceEquals(_playing, this)) _playing = null;
        _playback?.Dispose();
        _playback = null;
        ShowPlaying(false);
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_playback?.State == MeetingPlaybackState.Playing) Pause();
            else await PlayAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { Fail(exception); }
    }

    private async Task PlayAsync()
    {
        if (_playback is null)
        {
            if (_loading is not { } loading || RecordingPath is not { } path) return;
            PlayButton.IsEnabled = false;
            var opened = new MeetingRecordingPlaybackService(new KnownWaveform(_peaks));
            try { await opened.LoadAsync(new MeetingPlaybackTrack("Dictation", path), loading.Token); }
            catch
            {
                opened.Dispose();
                throw;
            }

            if (loading.IsCancellationRequested)
            {
                opened.Dispose();
                return;
            }

            _playback = opened;
            opened.Seek(_position);
            PlayButton.IsEnabled = true;
        }

        if (!ReferenceEquals(_playing, this)) _playing?.Pause();
        _playing = this;
        _playback.Play();
        ShowPlaying(true);
        _clock.Start();
    }

    private void Pause()
    {
        _playback?.Pause();
        _clock.Stop();
        ShowPlaying(false);
    }

    private void FollowPlayback()
    {
        if (_playback is not { } playback) return;
        _position = playback.Position;
        if (playback.State != MeetingPlaybackState.Playing)
        {
            _clock.Stop();
            ShowPlaying(false);
            if (_position >= playback.Duration - EndTolerance)
            {
                _position = TimeSpan.Zero;
                playback.Seek(_position);
            }
        }

        ShowPosition();
    }

    private void Waveform_Seeked(object? sender, double fraction)
    {
        _position = Duration * fraction;
        _playback?.Seek(_position);
        ShowPosition();
    }

    private void Player_PointerPressed(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    private void Fail(Exception exception)
    {
        new AppLogService().Error("A dictation recording could not be played.", exception);
        Close();
        ShowState(loading: false, failed: true);
    }

    private void ShowState(bool loading, bool failed)
    {
        LoadingState.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        Unavailable.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        Waveform.Visibility = loading || failed ? Visibility.Collapsed : Visibility.Visible;
        PlayButton.IsEnabled = !loading && !failed;
    }

    private void ShowPlaying(bool playing)
    {
        var action = playing ? "Pause recording" : "Play recording";
        PlayGlyph.Glyph = playing ? PauseIcon : PlayIcon;
        AutomationProperties.SetName(PlayButton, action);
        ToolTipService.SetToolTip(PlayButton, action);
    }

    private void ShowPosition()
    {
        var duration = Duration;
        TimeLabel.Text = $"{Clock(_position)} / {Clock(duration)}";
        Waveform.Progress = duration > TimeSpan.Zero ? Math.Clamp(_position / duration, 0, 1) : 0;
    }

    private static string Clock(TimeSpan time) => time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");

    private static IReadOnlyList<double> Normalized(IReadOnlyList<double> barHeights)
    {
        var amplitudes = barHeights.Select(height => Math.Clamp(((height - 4) / 20 - 0.04) / 0.96, 0, 1)).ToList();
        var loudest = Math.Max(amplitudes.DefaultIfEmpty(0).Max(), 0.01);
        return amplitudes.Select(amplitude => Math.Max(WaveformFloor, amplitude / loudest)).ToList();
    }

    private sealed class KnownWaveform(IReadOnlyList<double> peaks) : IWaveformPeakCache
    {
        public Task<IReadOnlyList<double>?> TryGetAsync(string sourcePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<double>?>(peaks);

        public Task SaveAsync(string sourcePath, IReadOnlyList<double> sampled, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveForSourceAsync(string sourcePath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<int> CleanupAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
