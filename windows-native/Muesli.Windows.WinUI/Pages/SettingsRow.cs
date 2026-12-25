using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SettingsRow : Grid
{
    private const double StackedBelowWidth = 540;
    private bool _stacked;

    public SettingsRow()
    {
        Padding = new Thickness(0, 4, 0, 4);
        ColumnSpacing = 20;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        SizeChanged += (_, args) => Stack(args.NewSize.Width < StackedBelowWidth);
    }

    private void Stack(bool stacked)
    {
        if (_stacked == stacked || Children.Count != 2 || Children[1] is ToggleSwitch or TextBlock) return;
        _stacked = stacked;
        RowDefinitions.Clear();
        if (stacked)
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        RowSpacing = stacked ? 8 : 0;
        var control = (FrameworkElement)Children[1];
        SetRow(control, stacked ? 1 : 0);
        SetColumn(control, stacked ? 0 : 1);
        SetColumnSpan(control, stacked ? 2 : 1);
        control.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }
}
