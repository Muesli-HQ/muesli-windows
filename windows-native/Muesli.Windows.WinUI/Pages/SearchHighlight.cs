using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Muesli.Windows.Services.Persistence;
using Muesli.Windows.WinUI.Themes;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SearchHighlight : DependencyObject
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(object), typeof(SearchHighlight), new PropertyMetadata(null, OnSourceChanged));

    public static object? GetSource(TextBlock block) => block.GetValue(SourceProperty);

    public static void SetSource(TextBlock block, object? value) => block.SetValue(SourceProperty, value);

    private static void OnSourceChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBlock block) return;
        block.ActualThemeChanged -= Draw;
        block.ActualThemeChanged += Draw;
        Draw(block, args);
    }

    private static void Draw(FrameworkElement element, object args)
    {
        var block = (TextBlock)element;
        block.Inlines.Clear();
        if (GetSource(block) is not SearchExcerpt excerpt) return;
        var written = 0;
        foreach (var match in excerpt.Highlights)
        {
            if (match.Start > written) block.Inlines.Add(new Run { Text = excerpt.Text[written..match.Start] });
            block.Inlines.Add(new Run
            {
                Text = excerpt.Text.Substring(match.Start, match.Length),
                Foreground = ThemeBrushes.Get("MuesliAccentTextBrush"),
                FontWeight = FontWeights.SemiBold
            });
            written = match.Start + match.Length;
        }

        if (written < excerpt.Text.Length) block.Inlines.Add(new Run { Text = excerpt.Text[written..] });
    }
}
