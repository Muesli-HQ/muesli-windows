using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class ProviderKeyStatus : UserControl
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.Register(
        nameof(Key), typeof(string), typeof(ProviderKeyStatus), new PropertyMetadata(""));

    public ProviderKeyStatus() => InitializeComponent();

    public string Key
    {
        get => (string)GetValue(KeyProperty);
        set => SetValue(KeyProperty, value);
    }

    private Visibility Shows(string key) => SettingsPage.BoolToVisibility(!string.IsNullOrWhiteSpace(key));

    private Visibility Hides(string key) => SettingsPage.BoolToVisibility(string.IsNullOrWhiteSpace(key));
}
