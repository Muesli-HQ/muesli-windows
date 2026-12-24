using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingsRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Meeting { get; set; }
    public DataTemplate? Person { get; set; }
    public DataTemplate? PersonMeeting { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        MeetingPersonListItem => Person,
        PersonMeetingListItem => PersonMeeting,
        _ => Meeting
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
