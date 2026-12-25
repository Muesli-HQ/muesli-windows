using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Windows.Storage.Pickers;

namespace Muesli.Windows.WinUI.Pages;

public sealed record GranolaPreviewItem(string Title, string Detail)
{
    public override string ToString() => $"{Title}, {Detail}";
}

public sealed partial class GranolaImportDialog : ContentDialog
{
    private const int PreviewLimit = 50;

    private IReadOnlyList<GranolaImportRecord> _records = [];
    private bool _busy;

    public GranolaImportDialog(XamlRoot root)
    {
        XamlRoot = root;
        RequestedTheme = Themes.ThemeBrushes.CurrentTheme;
        InitializeComponent();
    }

    public bool ImportedMeetings { get; private set; }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        picker.FileTypeFilter.Add(".zip");
        picker.FileTypeFilter.Add(".csv");
        var paths = (await picker.PickMultipleFilesAsync()).Select(file => file.Path).ToList();
        if (paths.Count == 0) return;
        _records = [];
        await RunAsync(async () => _records = await Task.Run(() => GranolaImport.Read(paths)), "");
        ShowPreview();
    }

    private void ShowPreview()
    {
        var hasRecords = _records.Count > 0;
        PreviewPanel.Visibility = hasRecords ? Visibility.Visible : Visibility.Collapsed;
        Guide.Visibility = hasRecords ? Visibility.Collapsed : Visibility.Visible;
        ChooseButton.Content = hasRecords ? "Choose different files…" : "Choose ZIP or CSV…";
        PrimaryButtonText = !hasRecords ? "" : _records.Count == 1 ? "Import 1 meeting" : $"Import {_records.Count:N0} meetings";
        PreviewList.ItemsSource = _records.Take(PreviewLimit).Select(record => new GranolaPreviewItem(
            string.IsNullOrWhiteSpace(record.Title) ? "Untitled document" : record.Title,
            $"Created {MeetingBrowser.Timestamp(record.CreatedAt.LocalDateTime, CultureInfo.CurrentCulture)}" +
            (string.IsNullOrWhiteSpace(record.Workspace) ? "" : $" · {record.Workspace}"))).ToList();
        PreviewNote.Text = (_records.Count > PreviewLimit ? $"Previewing the first {PreviewLimit} meetings. " : "") +
            $"New meetings go into the “{GranolaImport.FolderName}” folder. Meetings you already imported are kept as they are.";
    }

    private async void Import_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        GranolaImportReport? report = null;
        await RunAsync(async () => report = await Task.Run(() => App.Library.ImportGranola(_records)), "Nothing was imported. ");
        if (report is null) return;
        ImportedMeetings = report.Imported > 0;
        ResultText.Text = ImportedMeetings ? "Your meetings have been imported." : "These meetings are already in Muesli.";
        ResultPanel.Visibility = Visibility.Visible;
        PreviewPanel.Visibility = Visibility.Collapsed;
        ChooseButton.Visibility = Visibility.Collapsed;
        PrimaryButtonText = "";
        CloseButtonText = "Done";
    }

    private async Task RunAsync(Func<Task> work, string failurePrefix)
    {
        SetBusy(true);
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            await work();
        }
        catch (Exception exception)
        {
            ErrorText.Text = failurePrefix + exception.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ChooseButton.IsEnabled = !busy;
        IsPrimaryButtonEnabled = !busy;
    }

    private void CloseGuide_Click(object sender, RoutedEventArgs e) => LargeGuide.Hide();

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args) => args.Cancel = _busy;
}
