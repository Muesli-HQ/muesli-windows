using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class FormattingSetupCard : UserControl
{
    public event EventHandler? SetUpRequested;

    public FormattingSetupCard()
    {
        InitializeComponent();
        ShowWhenNeeded();
        Loaded += (_, _) => ShowWhenNeeded();
    }

    private void ShowWhenNeeded()
    {
        var settings = App.Settings.Load();
        var offered = !settings.DictationFormattingSetupDismissed &&
            settings.DictationAppFormattingRules.Count == 0 &&
            OnboardingUseCases.IncludesDictation(settings.OnboardingUseCase);
        Visibility = offered ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetUp_Click(object sender, RoutedEventArgs e) => SetUpRequested?.Invoke(this, EventArgs.Empty);

    private async void Skip_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            App.Settings.Save(App.Settings.Load() with { DictationFormattingSetupDismissed = true });
            if (sender is Control { FocusState: not FocusState.Keyboard }) (App.Window as MainWindow)?.ShellPage?.FocusPageWithoutRing();
            ShowWhenNeeded();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await App.Dialogs.ShowWarningAsync(exception.Message, "Could not save the setting");
        }
    }
}
