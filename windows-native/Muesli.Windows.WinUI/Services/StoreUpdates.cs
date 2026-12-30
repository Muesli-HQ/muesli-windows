#if MUESLI_STORE
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Core.Services;
using Windows.ApplicationModel;
using Windows.Services.Store;
using Windows.Storage;

namespace Muesli.Windows.WinUI.Services;

internal static class StoreUpdates
{
    private const string Reminder = "StoreUpdateReminderUtc";
    internal static readonly StoreUpdatePolicy Policy = new(
        () => App.Meetings.IsBusy || App.Meetings.IsStarting || App.Meetings.IsRecording ||
              App.Meetings.IsPaused || App.Meetings.HasNotesInProgress ||
              App.Dictation.IsRecording || App.Dictation.IsBusy || App.Dictation.IsTranscribing ||
              App.Dictation.IsAuxiliarySession, FindUpdateAsync);

    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private static InfoBar? _bar;
    private static bool _stopped;
    private static bool _checking;

    private static async Task<Func<Task<bool>>?> FindUpdateAsync()
    {
        var package = Package.Current;
        if (_stopped || package.SignatureKind != PackageSignatureKind.Store ||
            package.Id.FamilyName != "MuesliHQ.MuesliVoiceMeetingNotes_jjkgdeby5rbtr")
            throw new InvalidOperationException("This package is not the Store distribution.");

        var store = StoreContext.GetDefault();
        WinRT.Interop.InitializeWithWindow.Initialize(store, App.WindowHandle);
        var updates = await store.GetAppAndOptionalStorePackageUpdatesAsync();
        var appUpdates = updates.Where(u => u.Package.Id.FamilyName == package.Id.FamilyName).ToArray();
        if (appUpdates.Length == 0) return null;
        return async () =>
        {
            if (_stopped) return false;
            var result = await store.RequestDownloadAndInstallStorePackageUpdatesAsync(appUpdates);
            return result.OverallState == StorePackageUpdateState.Completed;
        };
    }

    internal static void Attach(Grid host, Frame content, FrameworkElement chat)
    {
        host.RowDefinitions.Insert(0, new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(content, 1);
        Grid.SetRow(chat, 2);
        var install = new Button { Content = "Update now" };
        var later = new Button { Content = "Remind me later" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(install);
        actions.Children.Add(later);
        var bar = new InfoBar { IsClosable = false, Content = actions, Title = "Muesli update available" };
        _bar = bar;
        host.Children.Add(bar);
        install.Click += async (_, _) => await CheckAsync(install: true);
        later.Click += (_, _) =>
        {
            Policy.RemindAfter = DateTimeOffset.UtcNow.AddDays(1);
            bar.IsOpen = false;
            try { ApplicationData.Current.LocalSettings.Values[Reminder] = Policy.RemindAfter.ToUnixTimeSeconds(); }
            catch (Exception) { /* Still honor this session's reminder. */ }
        };
    }

    internal static void Start()
    {
        try
        {
            if (ApplicationData.Current.LocalSettings.Values[Reminder] is long seconds)
                Policy.RemindAfter = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (Exception) { /* Ignore unavailable or invalid local settings. */ }
        Timer.Tick += Tick;
        Timer.Start();
    }

    internal static void Stop()
    {
        _stopped = true;
        Timer.Stop();
        Timer.Tick -= Tick;
        _bar = null;
    }

    private static async void Tick(object? sender, object e)
    {
        Timer.Interval = TimeSpan.FromMinutes(1);
        if (_bar?.IsOpen == false) await CheckAsync(manual: false);
    }

    internal static async Task<string> CheckAsync(bool manual = true, bool install = false)
    {
        if (_checking) return "A Microsoft Store check is already in progress.";
        _checking = true;
        try
        {
            if (_bar != null) _bar.IsEnabled = false;
            var result = await Policy.CheckAsync(DateTimeOffset.UtcNow, manual, install);
            var message = result switch
            {
                StoreUpdateResult.Current => "Microsoft Store reports that Muesli is up to date.",
                StoreUpdateResult.Available => "Microsoft Store may restart Muesli to finish the update.",
                StoreUpdateResult.Deferred => "Finish recording or processing before updating Muesli.",
                StoreUpdateResult.Completed => "Update complete. Restart Muesli to use the new version.",
                StoreUpdateResult.Interrupted => "Update did not finish. Try again when ready.",
                _ => "Microsoft Store is unavailable. Check your connection and try again."
            };
            if (_bar != null && (manual || result == StoreUpdateResult.Available))
            {
                _bar.IsOpen = install || result == StoreUpdateResult.Available;
                _bar.Message = message;
                if (result is StoreUpdateResult.Current or StoreUpdateResult.Completed)
                {
                    _bar.IsOpen = install;
                    _bar.Title = "Microsoft Store";
                    _bar.IsClosable = true;
                    if (_bar.Content is StackPanel panel) panel.Visibility = Visibility.Collapsed;
                }
                else
                {
                    _bar.Title = "Muesli update available";
                    _bar.IsClosable = false;
                    if (_bar.Content is StackPanel panel) panel.Visibility = Visibility.Visible;
                }
            }
            return message;
        }
        finally
        {
            if (_bar != null) _bar.IsEnabled = true;
            _checking = false;
        }
    }
}
#endif
