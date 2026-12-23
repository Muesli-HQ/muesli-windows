using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Muesli.Windows.Core.Services;
using Color = Windows.UI.Color;

namespace Muesli.Windows.WinUI.Indicator;

/// <summary>
/// The pill's five bars, drawn as composition shapes. Resizing elements instead sends every frame
/// through layout, which rounds each bar's height and position to whole pixels, so the bars hop up
/// and down around their centre while they move.
/// </summary>
internal sealed partial class WaveformBars : Grid
{
    private readonly Color _color;
    private readonly float _barWidth;
    private readonly (CompositionRoundedRectangleGeometry Shape, CompositionColorBrush Fill, float Left)[] _bars;

    public WaveformBars(Color color, double scale)
    {
        var (barWidth, pitch) = IndicatorWaveform.BarGeometry(scale);
        _color = color;
        _barWidth = (float)barWidth;
        _bars = new (CompositionRoundedRectangleGeometry, CompositionColorBrush, float)[IndicatorWaveform.BarCount];
        Width = pitch * (_bars.Length - 1) + barWidth;
        Height = IndicatorWaveform.BarHeight(1);
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;

        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        var layer = compositor.CreateShapeVisual();
        layer.Size = new Vector2((float)Width, (float)Height);
        for (var index = 0; index < _bars.Length; index++)
        {
            var shape = compositor.CreateRoundedRectangleGeometry();
            shape.CornerRadius = new Vector2(_barWidth / 2);
            var fill = compositor.CreateColorBrush(color);
            var sprite = compositor.CreateSpriteShape(shape);
            sprite.FillBrush = fill;
            layer.Shapes.Add(sprite);
            _bars[index] = (shape, fill, (float)(pitch * index));
            Draw(index, IndicatorWaveform.BarHeight(0), IndicatorWaveform.LevelOpacity);
        }

        ElementCompositionPreview.SetElementChildVisual(this, layer);
    }

    public int Count => _bars.Length;

    public void Draw(int index, double height, double opacity)
    {
        var (shape, fill, left) = _bars[index];
        shape.Size = new Vector2(_barWidth, (float)height);
        shape.Offset = new Vector2(left, (float)((Height - height) / 2));
        fill.Color = Color.FromArgb((byte)(_color.A * opacity), _color.R, _color.G, _color.B);
    }
}
