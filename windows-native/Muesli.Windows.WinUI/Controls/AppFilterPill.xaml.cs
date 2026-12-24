using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Themes;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class AppFilterPill : UserControl
{
    private const string AllApps = "All apps";

    public static readonly DependencyProperty AppsProperty = DependencyProperty.Register(
        nameof(Apps), typeof(IReadOnlyList<DictationApp>), typeof(AppFilterPill), new PropertyMetadata(null, (owner, _) => ((AppFilterPill)owner).Show()));

    public static readonly DependencyProperty SelectedAppProperty = DependencyProperty.Register(
        nameof(SelectedApp), typeof(DictationApp), typeof(AppFilterPill), new PropertyMetadata(null, (owner, _) => ((AppFilterPill)owner).Show()));

    public AppFilterPill()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Show();
        Show();
    }

    public IReadOnlyList<DictationApp>? Apps
    {
        get => (IReadOnlyList<DictationApp>?)GetValue(AppsProperty);
        set => SetValue(AppsProperty, value);
    }

    public DictationApp? SelectedApp
    {
        get => (DictationApp?)GetValue(SelectedAppProperty);
        set => SetValue(SelectedAppProperty, value);
    }

    private void Show()
    {
        var selected = SelectedApp;
        Visibility = selected is not null || Apps is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        RestingGlyph.Visibility = selected is null ? Visibility.Visible : Visibility.Collapsed;
        SelectedIcon.Target = selected;
        Label.Text = selected?.Name ?? "Apps";
        FilterPills.Tone(Pill, active: selected is not null);
        AutomationProperties.SetItemStatus(Pill, selected?.Name ?? AllApps);
        ToolTipService.SetToolTip(Pill, selected is null ? "Filter by destination app" : $"Showing dictations for {selected.Name}");
    }

    private void Menu_Opening(object? sender, object e)
    {
        Menu.Items.Clear();
        Menu.Items.Add(Choice(AllApps, null));
        if (Apps is not { Count: > 0 } apps) return;
        Menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var app in apps) Menu.Items.Add(Choice(app.Name, app));
    }

    private RadioMenuFlyoutItem Choice(string text, DictationApp? app)
    {
        var item = new RadioMenuFlyoutItem { Text = text, GroupName = nameof(AppFilterPill), IsChecked = SelectedApp?.Id == app?.Id };
        item.Click += (_, _) => SelectedApp = app;
        return item;
    }
}

internal static class FilterPills
{
    public static void Tone(Button pill, bool active)
    {
        pill.Foreground = ThemeBrushes.Get(active ? "MuesliAccentTextBrush" : "MuesliTextTertiaryBrush");
        if (active) pill.Background = ThemeBrushes.Get("MuesliAccentMutedBrush");
        else pill.ClearValue(Control.BackgroundProperty);
    }
}
