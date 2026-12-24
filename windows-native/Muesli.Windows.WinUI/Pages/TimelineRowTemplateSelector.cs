using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class TimelineRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Dictation { get; set; }
    public DataTemplate? Meeting { get; set; }
    public DataTemplate? AutoType { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => (item as WinUiTimelineEntry)?.Kind switch
    {
        WinUiTimelineKind.Meeting => Meeting,
        WinUiTimelineKind.AutoType => AutoType,
        _ => Dictation
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
