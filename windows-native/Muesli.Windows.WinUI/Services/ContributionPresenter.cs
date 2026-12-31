using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
using Windows.System;

namespace Muesli.Windows.WinUI.Services;

/// <summary>One presenter for the lifetime of the dashboard, including time spent in the tray.</summary>
internal sealed class ContributionPresenter(Func<bool> blocked, Action<string> log)
{
    private readonly DispatcherTimer _settled = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly AtomicJsonFile _json = new();
    private readonly string _path = Path.Combine(App.Library.Profile.RootDirectory, "contribution-milestones.json");
    private ContributionMilestones? _session;
    private ContributionProgress? _saved;
    private ContentDialog? _dialog;
    private long? _revision;
    private bool _reading;
    private bool _stopped;
    private int _queued;

    internal event Action? ShareCountChanged;
    internal long? ShareCount => _session?.ShareCount;

    private static bool Busy =>
#if MUESLI_STORE
        StoreUpdates.Policy.Busy;
#else
        App.Meetings.IsBusy || App.Meetings.IsStarting || App.Meetings.IsRecording || App.Meetings.IsPaused ||
        App.Meetings.HasNotesInProgress || App.Dictation.IsRecording || App.Dictation.IsBusy ||
        App.Dictation.IsTranscribing || App.Dictation.IsAuxiliarySession;
#endif

    internal void Start()
    {
        _settled.Tick += Check;
        App.Window.Activated += Activated;
        App.Library.HistoryChanged += Schedule;
        App.Dictation.Changed += ActivityChanged;
        App.Meetings.Changed += ActivityChanged;
        // Establish the baseline even on a hidden launch, before the first trip back to the dashboard.
        Schedule();
    }

    internal void Stop()
    {
        _stopped = true;
        _settled.Stop();
        App.Window.Activated -= Activated;
        App.Library.HistoryChanged -= Schedule;
        App.Dictation.Changed -= ActivityChanged;
        App.Meetings.Changed -= ActivityChanged;
        Interrupt();
    }

    private void Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) Schedule();
    }

    private void ActivityChanged(object? sender, EventArgs args) => Schedule();

    private void Schedule()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0) return;
        App.DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (_stopped) return;
            // Never query SQLite on capture or paste notifications. Coalesce the idle callbacks.
            if (Busy)
            {
                Interrupt();
                return;
            }
            if (!_reading) _settled.Start();
        });
    }

    private void Interrupt()
    {
        var dialog = _dialog;
        _dialog = null; // Hiding for capture is not a user choosing Later.
        dialog?.Hide();
    }

    private async void Check(object? sender, object args)
    {
        _settled.Stop();
        if (_stopped || _reading || Busy) return;
        try
        {
            var revision = App.Library.Revision;
            if (_revision != revision)
            {
                Interrupt();
                if (App.Library.History is not SqliteLibraryHistoryAdapter history) return;
                _reading = true;
                try
                {
                    var saved = _saved;
                    var (totals, progress) = await Task.Run(() =>
                        (history.ReadContributionTotals(), saved ?? _json.Load(_path, new ContributionProgress()).Value));
                    if (_stopped) return;
                    if (revision != App.Library.Revision || Busy)
                    {
                        Schedule();
                        return;
                    }
                    _saved ??= progress;
                    _session ??= new ContributionMilestones(progress);
                    _session.Refresh(totals);
                    _revision = revision;
                    SaveProgress();
                    ShareCountChanged?.Invoke();
                }
                finally { _reading = false; }
            }

            if (_dialog != null || _session?.Prompt is not { } prompt || !App.Window.AppWindow.IsVisible ||
                GetForegroundWindow() != App.WindowHandle || App.Window.Content.XamlRoot is not { } root) return;
            if (blocked() || VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count != 0)
            {
                _settled.Start();
                return;
            }
            await ShowAsync(root, prompt);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"Milestone check deferred ({error.GetType().Name}).");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private async Task ShowAsync(XamlRoot root, ContributionPrompt prompt)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = prompt.Message, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8) });
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ((FrameworkElement)App.Window.Content).ActualTheme,
            Title = prompt.Title,
            Content = panel,
            CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Close
        };
        ContributionAction? choice = null;
        foreach (var action in prompt.Actions)
        {
            var button = new Button
            {
                Content = action switch
                {
                    ContributionAction.GitHub => "Star on GitHub",
                    ContributionAction.Coffee => "Buy Me a Coffee",
                    ContributionAction.Tweet => "Tweet about muesli",
                    ContributionAction.LinkedIn => "Post about muesli on LinkedIn",
                    _ => throw new ArgumentOutOfRangeException()
                },
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetAutomationId(button, $"Milestone{action}");
            if (action == ContributionAction.LinkedIn) ToolTipService.SetToolTip(button, LinkedInTip);
            button.Click += (_, _) =>
            {
                choice = action;
                dialog.Hide();
            };
            panel.Children.Add(button);
        }

        _dialog = dialog;
        try
        {
            await dialog.ShowAsync();
            if (_dialog != dialog || _stopped || Busy || blocked() || _revision != App.Library.Revision) return;
            _session!.Respond(choice);
            SaveProgress();
            if (choice is { } clicked) await OpenAsync(clicked, prompt.Count);
        }
        finally { if (_dialog == dialog) _dialog = null; }
    }

    internal async Task ShareAsync(ContributionAction action)
    {
        if (_stopped || Busy || blocked() || ShareCount is not { } count || _revision != App.Library.Revision ||
            action is not (ContributionAction.Tweet or ContributionAction.LinkedIn)) return;
        _session!.ShareFromAbout(action);
        SaveProgress();
        await OpenAsync(action, count);
    }

    private void SaveProgress()
    {
        if (_session is null || _saved == _session.Progress) return;
        try
        {
            _json.Save(_path, _session.Progress);
            _saved = _session.Progress;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log("Could not save milestone preferences for next launch.");
        }
    }

    internal const string LinkedInTip = "Copy the milestone text and open LinkedIn";

    private async Task OpenAsync(ContributionAction action, long count)
    {
        // LinkedIn sometimes drops the prefilled text. Copy only on this explicit user action.
        if (action == ContributionAction.LinkedIn)
        {
            try { await App.Clipboard.SetTextAsync(ContributionLinks.Message(count)); }
            catch (Exception) { log("Could not copy the LinkedIn milestone text."); }
        }
        try
        {
            if (!await Launcher.LaunchUriAsync(ContributionLinks.Destination(action, count)))
                log("Could not open the milestone link.");
        }
        catch (Exception) { log("Could not launch the browser for the milestone link."); }
    }
}
