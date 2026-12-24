using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingPeopleHeader : UserControl
{
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel),
        typeof(MeetingPeopleViewModel),
        typeof(MeetingPeopleHeader),
        new PropertyMetadata(null, (sender, _) => ((MeetingPeopleHeader)sender).Bindings.Update()));

    public MeetingPeopleHeader() => InitializeComponent();

    public MeetingPeopleViewModel ViewModel
    {
        get => (MeetingPeopleViewModel)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private async void Review_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.ReviewCommand.ExecuteAsync((sender as FrameworkElement)?.Tag);

    private void UndoMerge_Click(object sender, RoutedEventArgs e) =>
        ViewModel.UndoMergeCommand.Execute((sender as FrameworkElement)?.Tag);
}
