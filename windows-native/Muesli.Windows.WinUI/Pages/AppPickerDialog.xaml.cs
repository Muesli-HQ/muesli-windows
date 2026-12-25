using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class AppPickerItem(DictationApp app) : ObservableObject
{
    private bool _iconRequested;

    public DictationApp App => app;

    public string Name => app.Name;

    [ObservableProperty] public partial BitmapImage? Icon { get; private set; }

    public async void ShowIcon()
    {
        if (_iconRequested) return;
        _iconRequested = true;
        await InstalledAppIcons.SaveAsync(app);
        Icon = InstalledAppIcons.Source(app.Id);
    }

    public override string ToString() => Name;
}

public sealed partial class AppPickerDialog : ContentDialog
{
    private IReadOnlyList<AppPickerItem> _apps = [];

    public AppPickerDialog()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            var installed = await InstalledAppIcons.FindAppsAsync();
            _apps = installed.Select(app => new AppPickerItem(app)).ToList();
            Searching.Visibility = Visibility.Collapsed;
            ShowMatches();
        };
    }

    public DictationApp? Chosen { get; private set; }

    private void ShowMatches()
    {
        var query = SearchBox.Text.Trim();
        var matches = _apps.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        AppList.ItemsSource = matches;
        NoMatch.Visibility = SettingsPage.BoolToVisibility(matches.Count == 0 && Searching.Visibility == Visibility.Collapsed);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ShowMatches();

    private void AppList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        IsPrimaryButtonEnabled = AppList.SelectedItem is not null;

    private void AppList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue) ((AppPickerItem)args.Item).ShowIcon();
    }

    private void AppList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (AppList.SelectedItem is not AppPickerItem item) return;
        Chosen = item.App;
        Hide();
    }

    private void Add_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args) =>
        Chosen = (AppList.SelectedItem as AppPickerItem)?.App;

    private async void Browse_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try { Chosen = await BrowseAsync(); }
        catch (Exception exception)
        {
            new AppLogService().Error("An app could not be chosen for formatting.", exception);
            BrowseProblem.Visibility = Visibility.Visible;
        }
        finally
        {
            args.Cancel = Chosen is null;
            deferral.Complete();
        }
    }

    private static async Task<DictationApp?> BrowseAsync()
    {
        var picked = await App.FilePickers.PickOpenFileAsync(new FilePickerRequest("Choose an app for dictation formatting", [".exe"]));
        if (picked is null) return null;
        var version = FileVersionInfo.GetVersionInfo(picked.Path);
        return DictationApps.FromExecutable(picked.Path, version.FileDescription, version.ProductName);
    }
}
