#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.ComputerUse;
using Muesli.Windows.WinUI.Controls;
using Muesli.Windows.WinUI.Pages;

namespace Muesli.Windows.WinUI.Services;

internal static class MeetingLivePreview
{
    public static void ShowRecordingPage(MainWindow window, string state)
    {
        if (DeferUntilLoaded(window, () => ShowRecordingPage(window, state))) return;
        var surface = Use(state);
        App.LiveTranscript.UsePreview(surface);
        if (window.ShellPage?.FindName("ContentFrame") is not Frame frame) return;
        frame.Navigate(typeof(MeetingRecordingPage));
        if (state == "signal-lost") surface.LoseSource();
        if (state is "live" or "long-transcript" or "no-speech" or "no-captions" && frame.Content is MeetingRecordingPage page)
            page.ViewModel.ShowLiveTab = true;
    }

    public static void ShowTranscriptWindow(MeetingLiveTranscriptWindow window, string state)
    {
        window.UsePreview(Use(state));
        window.ShowForActiveMeeting();
    }

    public static void ShowScreenPicker(MainWindow window)
    {
        if (DeferUntilLoaded(window, () => ShowScreenPicker(window))) return;
        if (window.Content is not FrameworkElement { XamlRoot: { } root }) return;
        var sources = Enumerable.Range(1, 7).Select(index => new MeetingScreenSource($"window-preview-{index}", $"Sample app {index}",
                index == 2 ? "A deliberately long synthetic window title that must be cut off" : $"Synthetic window {index}", false, -1, 0, new CuaRect(0, 0, 0, 0)))
            .Append(new MeetingScreenSource("display-preview", "Display 1", "1920 × 1080", true, -1, 0, new CuaRect(0, 0, 0, 0)));
        _ = MeetingScreenSourcePicker.PickAsync(root, [.. sources]);
    }

    private static bool DeferUntilLoaded(MainWindow window, Action show)
    {
        if (window.ShellPage is not { IsLoaded: false } shell) return false;
        shell.Loaded += (_, _) => shell.DispatcherQueue.TryEnqueue(() => show());
        return true;
    }

    private static MeetingLivePreviewSurface Use(string state)
    {
        if (MeetingLiveSurfaces.Preview is MeetingLivePreviewSurface current) return current;
        var surface = new MeetingLivePreviewSurface(state.Trim().ToLowerInvariant());
        MeetingLiveSurfaces.Preview = surface;
        return surface;
    }
}
#endif
