using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;

namespace Muesli.Windows.WinUI.ViewModels;

// The meeting-summaries step shows what each provider needs right under the picker, as macOS
// setup does: a sign-in button for ChatGPT, Connect OpenRouter or a typed key, an API key for
// OpenAI and Anthropic, the sign-in state for Claude Code, and a note for Ollama. Keys go straight
// to Windows Credential Manager; nothing here is written to the settings file.
public partial class OnboardingViewModel
{
    private CancellationTokenSource? _chatGptSignIn;
    private CancellationTokenSource? _openRouterSignIn;
    private bool _loadingSetupKey;

    [NotifyPropertyChangedFor(nameof(IsChatGptSignedOut))]
    [ObservableProperty] public partial bool IsChatGptSignedIn { get; private set; }
    [NotifyPropertyChangedFor(nameof(IsChatGptSignedOut))]
    [ObservableProperty] public partial bool IsChatGptSigningIn { get; private set; }

    [NotifyPropertyChangedFor(nameof(IsOpenRouterDisconnected))]
    [ObservableProperty] public partial bool IsOpenRouterConnected { get; private set; }
    [NotifyPropertyChangedFor(nameof(IsOpenRouterDisconnected))]
    [ObservableProperty] public partial bool IsOpenRouterConnecting { get; private set; }

    [NotifyPropertyChangedFor(nameof(ShowApiKeySetup))]
    [NotifyPropertyChangedFor(nameof(TypeKeyLabel))]
    [ObservableProperty] public partial bool IsTypingOpenRouterKey { get; private set; }
    public string TypeKeyLabel => IsTypingOpenRouterKey ? "Cancel manual key" : "Enter API key manually";

    [NotifyPropertyChangedFor(nameof(HasProviderProblem))]
    [ObservableProperty] public partial string ProviderProblem { get; private set; } = "";
    public bool HasProviderProblem => ProviderProblem.Length > 0;

    [ObservableProperty] public partial string ClaudeCodeSetupStatus { get; private set; } = "";
    [ObservableProperty] public partial bool IsClaudeCodeSignedIn { get; private set; }

    private bool SummariesReady => IsProviderReady(SetupProviderId, SetupApiKey);

    private bool IsProviderReady(string providerId, string apiKey) => OnboardingPresentation.SummariesReady(
        providerId,
        !string.IsNullOrWhiteSpace(apiKey),
        IsChatGptSignedIn,
        IsClaudeCodeSignedIn);

    partial void OnIsChatGptSignedInChanged(bool value) => RefreshActions();

    partial void OnIsClaudeCodeSignedInChanged(bool value) => RefreshActions();

    /// <summary>The API key of the selected provider (OpenAI, Anthropic or OpenRouter).</summary>
    [NotifyPropertyChangedFor(nameof(HasSetupApiKey))]
    [ObservableProperty] public partial string SetupApiKey { get; set; } = "";
    public bool HasSetupApiKey => !string.IsNullOrWhiteSpace(SetupApiKey);

    public bool IsChatGptSignedOut => !IsChatGptSignedIn && !IsChatGptSigningIn;
    public bool IsOpenRouterDisconnected => !IsOpenRouterConnected && !IsOpenRouterConnecting;

    [ObservableProperty] public partial string SetupProviderId { get; set; } = SummaryProviderDisclosure.ChatGpt;

    public bool IsClaudeCodeInstalled { get; }

    partial void OnSetupProviderIdChanged(string value)
    {
        ProviderProblem = "";
        IsTypingOpenRouterKey = false;
        if (!_isRendering) RefreshProviderSetup();
    }

    public bool ShowChatGptSetup => SetupProviderId == SummaryProviderDisclosure.ChatGpt;
    public bool ShowOpenRouterSetup => SetupProviderId == SummaryProviderDisclosure.OpenRouter;
    public bool ShowClaudeCodeSetup => SetupProviderId == SummaryProviderDisclosure.ClaudeCode;
    public bool ShowOllamaSetup => SetupProviderId == SummaryProviderDisclosure.Ollama;
    public bool ShowApiKeySetup => SetupKeySecret is not null && (!ShowOpenRouterSetup || IsTypingOpenRouterKey);

    public string SetupApiKeyPlaceholder => SetupProviderId switch
    {
        SummaryProviderDisclosure.Anthropic => "sk-ant-api...",
        SummaryProviderDisclosure.Gemini => "AIza... or AQ...",
        SummaryProviderDisclosure.OpenRouter => "sk-or-...",
        _ => "sk-..."
    };

    public string SetupApiKeyHelp => SetupProviderId switch
    {
        SummaryProviderDisclosure.Anthropic =>
            "Use an Anthropic API key for Claude meeting summaries. This is separate from Claude Code sign-in.",
        SummaryProviderDisclosure.Gemini =>
            "Use a Gemini API key from Google AI Studio for meeting summaries and optional Gemini dictation.",
        _ => ""
    };
    public bool HasSetupApiKeyHelp => SetupApiKeyHelp.Length > 0;

    private string? SetupKeySecret => SetupProviderId switch
    {
        SummaryProviderDisclosure.OpenAI => SettingsStore.OpenAISecretKey,
        SummaryProviderDisclosure.Anthropic => SettingsStore.AnthropicSecretKey,
        SummaryProviderDisclosure.Gemini => SettingsStore.GeminiSecretKey,
        SummaryProviderDisclosure.OpenRouter => SettingsStore.OpenRouterSecretKey,
        _ => null
    };

    private static string SavedKey(string providerId, MuesliSettings settings) => providerId switch
    {
        SummaryProviderDisclosure.OpenAI => settings.ResolvedOpenAIApiKey,
        SummaryProviderDisclosure.Anthropic => settings.ResolvedAnthropicApiKey,
        SummaryProviderDisclosure.Gemini => settings.ResolvedGeminiApiKey,
        SummaryProviderDisclosure.OpenRouter => settings.ResolvedOpenRouterApiKey,
        _ => ""
    };

    /// <summary>
    /// Ends a browser sign-in that is still waiting when the step is left or setup closes. Its
    /// local callback listener would otherwise stay up for minutes, and a late approval could
    /// save a credential into a view model that is no longer shown.
    /// </summary>
    private void CancelProviderSignIns()
    {
        foreach (var signIn in new[] { _openRouterSignIn, _chatGptSignIn })
        {
            try { signIn?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Shows the controls of the selected provider with what is already saved for it.</summary>
    private void RefreshProviderSetup()
    {
        var current = _settings.Load();
        _loadingSetupKey = true;
        try
        {
            SetupApiKey = SavedKey(SetupProviderId, current);
        }
        finally
        {
            _loadingSetupKey = false;
        }

        RefreshChatGptSetup();
        RefreshOpenRouterSetup();
        foreach (var name in new[]
                 {
                     nameof(ShowChatGptSetup), nameof(ShowOpenRouterSetup), nameof(ShowClaudeCodeSetup),
                     nameof(ShowOllamaSetup), nameof(ShowApiKeySetup),
                     nameof(SetupApiKeyPlaceholder), nameof(SetupApiKeyHelp), nameof(HasSetupApiKeyHelp)
                 })
        {
            OnPropertyChanged(name);
        }

        RefreshActions();

        if (ShowClaudeCodeSetup) _ = CheckClaudeCodeSetupAsync();
    }

    partial void OnSetupApiKeyChanged(string value)
    {
        if (_loadingSetupKey || SetupKeySecret is not { } secret) return;
        try
        {
            _settings.SaveProviderKey(secret, value ?? "");
            if (!IsTypingOpenRouterKey) RefreshOpenRouterSetup();
            RefreshActions();
        }
        catch (Exception exception)
        {
            ApplyStatus($"The key could not be saved: {exception.Message}");
        }
    }

    [RelayCommand]
    private void ToggleOpenRouterKey()
    {
        ProviderProblem = "";
        if (IsTypingOpenRouterKey) SetupApiKey = "";
        IsTypingOpenRouterKey = !IsTypingOpenRouterKey;
    }

    private void RefreshChatGptSetup() => IsChatGptSignedIn = ChatGptAuthManager.Shared?.IsSignedIn == true;

    [RelayCommand]
    private async Task SignInChatGptAsync()
    {
        if (ChatGptAuthManager.Shared is not { } auth || IsChatGptSigningIn) return;
        _chatGptSignIn = new CancellationTokenSource();
        IsChatGptSigningIn = true;
        ProviderProblem = "";
        var problem = "";
        try
        {
            await auth.SignInAsync(uri => global::Windows.System.Launcher.LaunchUriAsync(uri).AsTask(), _chatGptSignIn.Token);
        }
        catch (OperationCanceledException) { }
        catch (ChatGptAuthException exception) { problem = exception.Message; }
        catch (Exception exception) { problem = $"Sign-in failed: {exception.GetType().Name}"; }
        finally
        {
            IsChatGptSigningIn = false;
            _chatGptSignIn = null;
            RefreshChatGptSetup();
            if (ShowChatGptSetup) ProviderProblem = problem;
        }
    }

    private void RefreshOpenRouterSetup() =>
        IsOpenRouterConnected = !string.IsNullOrWhiteSpace(_settings.Load().ResolvedOpenRouterApiKey);

    [RelayCommand]
    private async Task ConnectOpenRouterAsync()
    {
        if (IsOpenRouterConnecting) return;
        _openRouterSignIn = new CancellationTokenSource();
        IsOpenRouterConnecting = true;
        IsTypingOpenRouterKey = false;
        ProviderProblem = "";
        var problem = "";
        try
        {
            var key = await new OpenRouterAuthFlow().SignInAsync(
                uri => global::Windows.System.Launcher.LaunchUriAsync(uri).AsTask(), _openRouterSignIn.Token);
            _settings.SaveProviderKey(SettingsStore.OpenRouterSecretKey, key);
        }
        catch (OperationCanceledException) { }
        catch (OpenRouterAuthException exception) { problem = exception.Message; }
        catch (Exception exception) { problem = $"OpenRouter sign-in failed: {exception.GetType().Name}"; }
        finally
        {
            IsOpenRouterConnecting = false;
            _openRouterSignIn = null;
            if (ShowOpenRouterSetup)
            {
                _loadingSetupKey = true;
                try { SetupApiKey = _settings.Load().ResolvedOpenRouterApiKey; }
                finally { _loadingSetupKey = false; }
            }

            RefreshOpenRouterSetup();
            RefreshActions();
            if (ShowOpenRouterSetup) ProviderProblem = problem;
        }
    }

    [RelayCommand]
    private async Task CheckClaudeCodeSetupAsync()
    {
        ClaudeCodeSetupStatus = "Checking Claude Code…";
        var path = _settings.Load().ClaudeCodeExecutablePath;
        ClaudeCodeStatus status;
        try
        {
            status = await Task.Run(() => ClaudeCodeSummarizer.CheckStatusAsync(path));
        }
        catch (Exception)
        {
            status = ClaudeCodeStatus.Unknown;
        }

        IsClaudeCodeSignedIn = status == ClaudeCodeStatus.SignedIn;

        ClaudeCodeSetupStatus = status switch
        {
            ClaudeCodeStatus.SignedIn => "Connected to Claude Code",
            ClaudeCodeStatus.SignedOut => "Claude Code is installed but not signed in. Run \"claude auth login\" in a terminal, then check again.",
            ClaudeCodeStatus.Unknown => "muesli could not check Claude Code's sign-in status.",
            _ => "Claude Code was not found on this PC. Install it, then check again."
        };
    }
}
