using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class ProviderConnectionRow : UserControl
{
    private const string FirstTestLabel = "Test connection";
    private CancellationTokenSource? _test;
    private SettingsPageViewModel? _viewModel;

    public ProviderConnectionRow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            AutomationProperties.SetAutomationId(TestButton, $"TestConnection-{ProviderId}{(IsForDictation ? "-dictation" : "")}");
            AutomationProperties.SetName(TestButton, $"Test {SummaryProviderDisclosure.For(ProviderId).DisplayName} connection");
        };
        Unloaded += (_, _) => Reset();
    }

    public string ProviderId { get; set; } = "";

    public bool IsForDictation { get; set; }

    public void Attach(SettingsPageViewModel viewModel)
    {
        _viewModel = viewModel;
        viewModel.PropertyChanged += (_, args) => ResetFor(args.PropertyName);
        foreach (var menu in viewModel.ModelMenus) menu.PropertyChanged += (_, _) => ResetFor(menu.Key);
    }

    private void ResetFor(string? field)
    {
        if (field?.StartsWith(ProviderId, StringComparison.OrdinalIgnoreCase) == true) Reset();
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.FlushPendingEdits();
        Reset();
        if (_viewModel.HasFieldError(ProviderId)) return;
        var test = _test = new CancellationTokenSource();
        Progress.IsActive = true;
        Progress.Visibility = Visibility.Visible;
        TestButton.Content = "Testing…";
        TestButton.IsEnabled = false;
        ProviderConnectionResult result;
        try
        {
            result = await ProviderConnectionTest.RunAsync(ProviderId, TestedSettings(), test.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception exception)
        {
            result = new ProviderConnectionResult(ProviderConnectionStatus.Other, exception.Message);
        }
        if (_test != test) return;
        Reset();
        ConnectedDot.Visibility = ConnectedLabel.Visibility = SettingsPage.BoolToVisibility(result.Works);
        FailedLabel.Visibility = Problem.Visibility = SettingsPage.BoolToVisibility(!result.Works);
        Problem.Text = result.Works ? "" : result.Message;
        TestButton.Content = result.Works ? "Test again" : "Retry";
    }

    private MuesliSettings TestedSettings()
    {
        var settings = App.Settings.Load();
        return IsForDictation
            ? settings with
            {
                OpenAIModel = OpenAIRealtimeProtocol.NormalizeModel(settings.OpenAIDictationModel),
                GeminiModel = GeminiTranscriptionClient.NormalizeModel(settings.GeminiDictationModel)
            }
            : settings;
    }

    private void Reset()
    {
        _test?.Cancel();
        _test = null;
        Progress.IsActive = false;
        Progress.Visibility = ConnectedDot.Visibility = ConnectedLabel.Visibility = FailedLabel.Visibility = Problem.Visibility = Visibility.Collapsed;
        TestButton.Content = FirstTestLabel;
        TestButton.IsEnabled = true;
    }
}
