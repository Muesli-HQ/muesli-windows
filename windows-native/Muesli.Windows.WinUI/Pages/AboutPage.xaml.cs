using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class AboutPage : Page
{
    public AboutPageViewModel ViewModel { get; } = new(
        App.Library,
        App.Settings,
        App.Clipboard,
        App.FilePickers,
        App.Dialogs,
        () => App.ShowOnboarding(explicitResume: true),
        App.ShowFeatureTour);

    public AboutPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadAsync();
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static bool Not(bool value) => !value;

    public static InfoBarSeverity StatusSeverity(bool isError) =>
        isError ? InfoBarSeverity.Error : InfoBarSeverity.Success;

    public static string UpdateGlyph(bool checksInApp) => checksInApp ? "\uE895" : "\uE8A7";

    /// <summary>macOS openManualDiagnosticReport; the support bundle stays one click away.</summary>
    private void OpenReport_Click(object sender, RoutedEventArgs e) =>
        _ = DiagnosticIncidentPrompts.ShowAsync(
            DiagnosticIncident.Create(DiagnosticIncident.ManualReport, DiagnosticIncident.ManualReport),
            "Support Bundle…",
            () => ViewModel.ExportSupportBundleCommand.Execute(null));
}
