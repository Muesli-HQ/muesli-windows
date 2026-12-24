using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public partial class InsightsShareViewModel(
    InsightsShareCardData card,
    IClipboardService clipboard,
    IFilePickerService filePickers,
    IShareService share) : ObservableObject
{
    private static readonly TimeSpan ConfirmationTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SharedFileLifetime = TimeSpan.FromDays(1);
    private static readonly string ShareRoot = Path.Combine(Path.GetTempPath(), "muesli-share");

    private readonly string _image = Path.Combine(
        ShareRoot, Guid.NewGuid().ToString("N"), $"muesli activity – {card.RangeLabel}.png");

    [ObservableProperty] public partial Uri? Preview { get; private set; }
    [ObservableProperty] public partial bool IsReady { get; private set; }
    [ObservableProperty] public partial string Confirmation { get; private set; } = "";
    [ObservableProperty] public partial string ErrorTitle { get; private set; } = "";
    [ObservableProperty] public partial string ErrorMessage { get; private set; } = "";

    public async Task RenderAsync()
    {
        await TryAsync("The image couldn’t be created", async () =>
        {
            await Task.Run(() =>
            {
                RemoveOldImages();
                InsightsShareImageService.SavePng(_image, card);
            });
            Preview = new Uri(_image);
            IsReady = true;
        });
    }

    [RelayCommand]
    private Task CopyAsync() => TryAsync("The image couldn’t be copied", async () =>
    {
        await clipboard.SetImageFileAsync(_image);
        _ = ConfirmAsync("Copied");
    });

    [RelayCommand]
    private Task SaveAsync() => TryAsync("The image couldn’t be saved", async () =>
    {
        var picked = await filePickers.PickSaveFileAsync(
            new FilePickerRequest("Save activity image", [".png"], Path.GetFileName(_image)));
        if (picked is null) return;
        await Task.Run(() => File.Copy(_image, picked.Path, overwrite: true));
        _ = ConfirmAsync("Saved");
    });

    [RelayCommand]
    private Task ShareAsync() => TryAsync("The image couldn’t be shared", () =>
        share.ShareFileAsync(_image, "My muesli activity", "A private snapshot with no transcripts or account details"));

    [RelayCommand]
    private void DismissError() => ErrorTitle = ErrorMessage = "";

    private async Task TryAsync(string failure, Func<Task> action)
    {
        DismissError();
        try
        {
            await action();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ErrorTitle = failure;
            ErrorMessage = exception.Message;
        }
    }

    private async Task ConfirmAsync(string message)
    {
        Confirmation = message;
        await Task.Delay(ConfirmationTime);
        if (Confirmation == message) Confirmation = "";
    }

    private static void RemoveOldImages()
    {
        if (!Directory.Exists(ShareRoot)) return;
        foreach (var folder in new DirectoryInfo(ShareRoot).EnumerateDirectories()
                     .Where(folder => DateTime.UtcNow - folder.CreationTimeUtc > SharedFileLifetime))
        {
            try { folder.Delete(recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
