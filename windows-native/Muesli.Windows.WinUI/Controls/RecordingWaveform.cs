using Muesli.Windows.WinUI.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>
/// macOS RecordingWaveformView: the waveform is the seek bar. Bars are centred, played bars use the
/// accent and the rest a faint tertiary, a 2-point playhead marks the position, and clicking or
/// dragging seeks. Left/Right step 5% for keyboard users.
/// </summary>
public sealed class RecordingWaveform : UserControl
{
    public static readonly DependencyProperty PeaksProperty = DependencyProperty.Register(
        nameof(Peaks), typeof(IReadOnlyList<double>), typeof(RecordingWaveform),
        new PropertyMetadata(null, (d, _) => ((RecordingWaveform)d).Rebuild()));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(RecordingWaveform),
        new PropertyMetadata(0d, (d, _) => ((RecordingWaveform)d).Recolor()));

    private readonly Canvas _canvas = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    // Moved with a render transform: sub-pixel and no layout pass, so it glides at frame rate.
    private readonly TranslateTransform _playheadOffset = new();
    private readonly Rectangle _playhead;
    private readonly List<Rectangle> _bars = [];

    public IReadOnlyList<double>? Peaks { get => (IReadOnlyList<double>?)GetValue(PeaksProperty); set => SetValue(PeaksProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }

    /// <summary>Raised with the requested position as a 0–1 fraction of the recording.</summary>
    public event EventHandler<double>? Seeked;

    public RecordingWaveform()
    {
        _playhead = new Rectangle { Width = 2, RadiusX = 1, RadiusY = 1, RenderTransform = _playheadOffset };
        Content = _canvas;
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "Seek recording");
        SizeChanged += (_, _) => Rebuild();
        ActualThemeChanged += (_, _) => Recolor();
        _canvas.PointerPressed += (_, e) => { _canvas.CapturePointer(e.Pointer); SeekTo(e); };
        _canvas.PointerMoved += (_, e) => { if (e.Pointer.IsInContact) SeekTo(e); };
        _canvas.PointerReleased += (_, e) => _canvas.ReleasePointerCapture(e.Pointer);
        KeyDown += (_, e) =>
        {
            double? target = e.Key switch
            {
                VirtualKey.Left => Progress - KeyboardStep,
                VirtualKey.Right => Progress + KeyboardStep,
                VirtualKey.Home => 0,
                VirtualKey.End => 1,
                _ => null
            };
            if (target is not { } position) return;
            e.Handled = true;
            Seek(position);
        };
    }

    private const double KeyboardStep = 0.05;

    private void Seek(double position)
    {
        var before = Progress;
        Seeked?.Invoke(this, Math.Clamp(position, 0, 1));
        FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            RangeValuePatternIdentifiers.ValueProperty, before * 100, Progress * 100);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SeekBarPeer(this);

    private sealed partial class SeekBarPeer(RecordingWaveform owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        public bool IsReadOnly => !owner.IsEnabled;
        public double LargeChange => KeyboardStep * 100;
        public double SmallChange => KeyboardStep * 100;
        public double Maximum => 100;
        public double Minimum => 0;
        public double Value => Math.Round(Math.Clamp(owner.Progress, 0, 1) * 100);
        public void SetValue(double value) => owner.Seek(value / 100);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(RecordingWaveform);
        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
    }

    private void SeekTo(PointerRoutedEventArgs e)
    {
        if (ActualWidth <= 0) return;
        Seeked?.Invoke(this, Math.Clamp(e.GetCurrentPoint(_canvas).Position.X / ActualWidth, 0, 1));
    }

    private void Rebuild()
    {
        _canvas.Children.Clear();
        _bars.Clear();
        var peaks = Peaks;
        double width = ActualWidth, height = ActualHeight;
        if (peaks is not { Count: > 0 } || width <= 0 || height <= 0) return;

        const double spacing = 2;
        var count = Math.Min(peaks.Count, Math.Max(48, (int)(width / 4)));
        var barWidth = Math.Max(1, (width - spacing * (count - 1)) / count);
        for (var index = 0; index < count; index++)
        {
            // Each visible bar shows the loudest peak in its slice of the source.
            var start = index * peaks.Count / count;
            var end = Math.Max(start + 1, (index + 1) * peaks.Count / count);
            var peak = 0d;
            for (var source = start; source < end; source++) peak = Math.Max(peak, peaks[source]);
            var barHeight = Math.Max(4, height * Math.Clamp(peak, 0, 1));
            var bar = new Rectangle { Width = barWidth, Height = barHeight, RadiusX = barWidth / 2, RadiusY = barWidth / 2 };
            Canvas.SetLeft(bar, index * (barWidth + spacing));
            Canvas.SetTop(bar, (height - barHeight) / 2);
            _bars.Add(bar);
            _canvas.Children.Add(bar);
        }
        _playhead.Height = height;
        _canvas.Children.Add(_playhead);
        Recolor();
    }

    private void Recolor()
    {
        if (_bars.Count == 0) return;
        var accent = ThemeBrushes.Get("MuesliAccentBrush");
        var rest = ThemeBrushes.Get("MuesliTextTertiaryBrush");
        var playedX = ActualWidth * Math.Clamp(Progress, 0, 1);
        foreach (var bar in _bars)
        {
            var played = Canvas.GetLeft(bar) <= playedX;
            var fill = played ? accent : rest;
            if (ReferenceEquals(bar.Fill, fill)) continue; // Per frame, only the bars just crossed change.
            bar.Fill = fill;
            bar.Opacity = played ? 1 : 0.24 / 0.56; // macOS: textTertiary at 24%; the brush already carries 56%.
        }
        _playhead.Fill = accent;
        _playheadOffset.X = Math.Max(0, Math.Min(playedX - 1, ActualWidth - 2));
    }
}
