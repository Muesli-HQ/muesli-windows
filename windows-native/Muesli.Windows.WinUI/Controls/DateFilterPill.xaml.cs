using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class DateFilterPill : UserControl
{
    public static readonly DependencyProperty OptionsProperty = DependencyProperty.Register(
        nameof(Options), typeof(IReadOnlyList<string>), typeof(DateFilterPill), new PropertyMetadata(null));

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(DateFilterPill), new PropertyMetadata(0, (owner, _) => ((DateFilterPill)owner).Show()));

    private static readonly Thickness IconFlushWithPageEdge = new(0, 0, -8, 0);

    public DateFilterPill()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Show();
        Show();
    }

    public IReadOnlyList<string>? Options
    {
        get => (IReadOnlyList<string>?)GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    private void Show()
    {
        var active = SelectedIndex > 0;
        Label.Text = new HistoryScope(SelectedIndex).DateLabel;
        Label.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetItemStatus(Pill, Label.Text);
        Pill.Margin = active ? default : IconFlushWithPageEdge;
        FilterPills.Tone(Pill, active);
    }

    private void Menu_Opening(object? sender, object e)
    {
        Menu.Items.Clear();
        foreach (var (index, option) in (Options ?? []).Index())
        {
            var item = new RadioMenuFlyoutItem { Text = option, GroupName = nameof(DateFilterPill), IsChecked = index == SelectedIndex };
            item.Click += (_, _) => SelectedIndex = index;
            Menu.Items.Add(item);
        }
    }
}
