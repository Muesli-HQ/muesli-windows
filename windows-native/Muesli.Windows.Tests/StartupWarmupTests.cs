using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;

namespace Muesli.Windows.Tests;

/// <summary>
/// The launch head start (<see cref="StartupWarmup"/>) runs beside the real launch work, so it must
/// never change what that work reads, fail visibly, or touch the profile.
/// </summary>
public sealed class StartupWarmupTests
{
    [Fact]
    public async Task ItFinishesQuietlyAndCanRunAgain()
    {
        await StartupWarmup.Begin().WaitAsync(TimeSpan.FromSeconds(30));
        await StartupWarmup.Begin().WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SettingsAndLibraryOpenedWhileItRunsAreUnaffected()
    {
        var directory = Directory.CreateTempSubdirectory("muesli-warmup-").FullName;
        try
        {
            var path = Path.Combine(directory, "windows-settings.json");
            var saved = new MuesliSettings { Hotkey = "F9", Theme = "dark", RecordingColorHex = "ff8800", OnboardingCompleted = true };
            new AtomicJsonFile().Save(path, saved);
            var before = Directory.GetFileSystemEntries(directory);

            var warmup = StartupWarmup.Begin();
            var loaded = new AtomicJsonFile().Load(path, new MuesliSettings());
            var data = Path.Combine(directory, "data");
            Assert.True(LibraryDatabaseStartup.Prepare(data).IsReady);
            await warmup.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(loaded.HadCorruption);
            Assert.Equal("F9", loaded.Value.Hotkey);
            Assert.Equal("dark", loaded.Value.Theme);
            Assert.Equal("ff8800", loaded.Value.RecordingColorHex);
            Assert.True(loaded.Value.OnboardingCompleted);
            Assert.True(LibraryDatabaseStartup.Prepare(data).IsReady);
            // Only the library created above is new.
            Assert.Equal(before.Append(data).Order(), Directory.GetFileSystemEntries(directory).Order());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LaunchStartsItFirstAndNeverWaitsForIt()
    {
        var app = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "App.xaml.cs"));
        var start = app.IndexOf("_startupWarmup = StartupWarmup.Begin();", StringComparison.Ordinal);
        Assert.True(start > 0);
        // Field initializers run in order, and creating the log reads the log folder.
        Assert.True(start < app.IndexOf("_log = new()", StringComparison.Ordinal));
        Assert.Equal(start, app.LastIndexOf("_startupWarmup", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHiddenTranscriptPanelIsBuiltAfterLaunchButAlwaysAvailable()
    {
        var app = File.ReadAllText(TestRepositoryLayout.Combine("windows-native", "Muesli.Windows.WinUI", "App.xaml.cs"));
        Assert.Contains("LiveTranscript => _liveTranscript ??= CreateLiveTranscript();", app, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(app, @"new MeetingLiveTranscriptWindow\("));
        Assert.Contains("_liveTranscript?.Dispose();", app, StringComparison.Ordinal);
        Assert.Contains("if (UserIsActive()) return;", app, StringComparison.Ordinal);

        // Hovering the pill shows the panel, creating it if needed; leaving the pill must not create it.
        var host = File.ReadAllText(TestRepositoryLayout.Combine(
            "windows-native", "Muesli.Windows.WinUI", "Services", "WinUiIndicatorHost.cs"));
        Assert.Contains("App.LiveTranscript.ShowOnIndicatorHover(", host, StringComparison.Ordinal);
        Assert.Contains("App.ExistingLiveTranscript?.ScheduleHoverExit();", host, StringComparison.Ordinal);
    }
}
