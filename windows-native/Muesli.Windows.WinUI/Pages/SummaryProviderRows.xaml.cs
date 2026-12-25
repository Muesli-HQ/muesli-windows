using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class SummaryProviderRows : UserControl
{
    public static readonly DependencyProperty ProviderIdProperty = DependencyProperty.Register(
        nameof(ProviderId), typeof(string), typeof(SummaryProviderRows), new PropertyMetadata(""));

    public static readonly DependencyProperty IsForCleanupProperty = DependencyProperty.Register(
        nameof(IsForCleanup), typeof(bool), typeof(SummaryProviderRows), new PropertyMetadata(false));

    public string ProviderId
    {
        get => (string)GetValue(ProviderIdProperty);
        set => SetValue(ProviderIdProperty, value);
    }

    public bool IsForCleanup
    {
        get => (bool)GetValue(IsForCleanupProperty);
        set => SetValue(IsForCleanupProperty, value);
    }

    public SettingsPageViewModel ViewModel { get; private set; } = null!;

    public SummaryProviderRows()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => UpdateClaudeCodeCheckButton();
        Loaded += (_, _) => UpdateClaudeCodeCheckButton();
    }

    public void Attach(SettingsPageViewModel viewModel)
    {
        ViewModel = viewModel;
        foreach (var row in new[] { OpenAIConnection, AnthropicConnection, GeminiConnection, OpenRouterConnection, OllamaConnection, LmStudioConnection, CustomConnection })
            row.Attach(viewModel);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(viewModel.IsClaudeCodeConnected)) UpdateClaudeCodeCheckButton();
        };
        Bindings.Update();
    }

    public static Visibility Shows(string providerId, string rowProviderId) =>
        SettingsPage.BoolToVisibility(providerId == rowProviderId);

    public static Visibility ShowsThinking(bool isForCleanup, bool hasThinkingLevels) =>
        SettingsPage.BoolToVisibility(!isForCleanup && hasThinkingLevels);

    private bool _claudeCodeCheckHovered;
    private bool _claudeCodeCheckFocused;

    private void ClaudeCodeCheckButton_HoverChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _claudeCodeCheckHovered = ClaudeCodeCheckButton.IsPointerOver;
        UpdateClaudeCodeCheckButton();
    }

    private void ClaudeCodeCheckButton_FocusChanged(object sender, RoutedEventArgs e)
    {
        // Keyboard users get the same reveal as the pointer: focusing the button offers the check.
        _claudeCodeCheckFocused = ClaudeCodeCheckButton.FocusState == FocusState.Keyboard;
        UpdateClaudeCodeCheckButton();
    }

    /// <summary>
    /// Green "Connected" while Claude Code is found and signed in; "Check again" when it is not,
    /// or while the pointer or keyboard focus is on the button.
    /// </summary>
    private void UpdateClaudeCodeCheckButton()
    {
        if (ClaudeCodeCheckButton is null || ViewModel is null) return;
        var showConnected = ViewModel.IsClaudeCodeConnected && !_claudeCodeCheckHovered && !_claudeCodeCheckFocused;
        ClaudeCodeCheckLabel.Text = showConnected ? "Connected" : "Check again";
        // Segoe Fluent CheckMark / Refresh.
        ClaudeCodeCheckIcon.Glyph = showConnected ? "" : "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ClaudeCodeCheckButton,
            ViewModel.IsClaudeCodeConnected ? "Claude Code connected. Check again" : "Check Claude Code again");
        if (showConnected)
        {
            var success = Themes.ThemeBrushes.Get("MuesliSuccessTextBrush", ActualTheme);
            ClaudeCodeCheckButton.Background = Themes.ThemeBrushes.Get("MuesliSuccessMutedBrush", ActualTheme);
            ClaudeCodeCheckButton.BorderBrush = success;
            ClaudeCodeCheckButton.Foreground = success;
            ClaudeCodeCheckIcon.Foreground = success;
            ClaudeCodeCheckLabel.Foreground = success;
        }
        else
        {
            ClaudeCodeCheckButton.ClearValue(Control.BackgroundProperty);
            ClaudeCodeCheckButton.ClearValue(Control.BorderBrushProperty);
            ClaudeCodeCheckButton.ClearValue(Control.ForegroundProperty);
            ClaudeCodeCheckIcon.ClearValue(IconElement.ForegroundProperty);
            ClaudeCodeCheckLabel.ClearValue(TextBlock.ForegroundProperty);
        }
    }
}
