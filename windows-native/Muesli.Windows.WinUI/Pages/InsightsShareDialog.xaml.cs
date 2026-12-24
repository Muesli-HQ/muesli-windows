using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class InsightsShareDialog : ContentDialog
{
    public InsightsShareViewModel ViewModel { get; }

    public InsightsShareDialog(XamlRoot root, InsightsShareCardData card)
    {
        ViewModel = new InsightsShareViewModel(card, App.Clipboard, App.FilePickers, App.Share);
        XamlRoot = root;
        RequestedTheme = ThemeBrushes.CurrentTheme;
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.RenderAsync();
    }

    public ImageSource? Picture(Uri? source) => source is null ? null : new BitmapImage(source);

    public bool IsEmpty(string text) => text.Length == 0;

    public Visibility WhenText(string text) => WhenTrue(text.Length > 0);

    public Visibility WhenTrue(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public Visibility WhenFalse(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void Done_Click(object sender, RoutedEventArgs e) => Hide();
}
