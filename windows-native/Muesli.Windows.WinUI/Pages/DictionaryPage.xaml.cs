using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Controls;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class DictionaryPage : Page
{
    public DictionaryPageViewModel ViewModel { get; } = new(App.Library, App.Settings, App.FilePickers, App.Dialogs);

    /// <summary>WinUI allows one dialog at a time and fails the second, so a double click opens one.</summary>
    private bool _editorOpen;

    public DictionaryPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, _) => UpdateState();
        Loaded += (_, _) =>
        {
            ViewModel.Load();
            ApplyResponsiveLayout(ActualWidth);
            UpdateState();
            App.Settings.Changed += OnSettingsChanged;
        };
        Unloaded += (_, _) => App.Settings.Changed -= OnSettingsChanged;
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    /// <summary>A suggestion saved by the correction monitor shows up while this page is open.</summary>
    private void OnSettingsChanged(object? sender, MuesliSettings settings) =>
        DispatcherQueue.TryEnqueue(() => ViewModel.RefreshSuggestions(settings));

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateState()
    {
        EmptyState.Visibility = BoolToVisibility(!ViewModel.HasItems);
        EmptyStateIcon.Glyph = ViewModel.IsWords ? "\uE82D" : "\uE8D2";
        DictionaryList.Visibility = BoolToVisibility(ViewModel.HasItems);
        SuggestionPanel.Visibility = BoolToVisibility(ViewModel.IsWords && ViewModel.HasSuggestions);
        PaginationBar.Visibility = BoolToVisibility(ViewModel.HasPreviousPage || ViewModel.HasNextPage);
        StatusBar.Severity = ViewModel.IsStatusError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
    }

    private void SectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is null) return;
        ViewModel.ShowSection(sender.SelectedItem == ShortcutsTab ? DictionaryEntryKind.Shortcut : DictionaryEntryKind.Vocabulary);
    }

    private async void Add_Click(object sender, RoutedEventArgs e) =>
        await EditAsync(new DictionaryEntryDraft { Kind = ViewModel.Section }, null);

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DictionaryListItem { Entry: var entry })
            await EditAsync(DictionaryEntryDraft.From(entry), entry);
    }

    private async Task EditAsync(DictionaryEntryDraft draft, DictionaryEntryRecord? original)
    {
        if (_editorOpen) return;
        _editorOpen = true;
        try
        {
            var title = (original is null ? "Add " : "Edit ") + (draft.Kind == DictionaryEntryKind.Shortcut ? "shortcut" : "word");
            var editor = new DictionaryEntryEditor(draft, edited => ViewModel.Save(edited, original));
            var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = editor };
            AutomationProperties.SetName(dialog, title);
            editor.CloseRequested += dialog.Hide;
            dialog.Opened += (_, _) => editor.FocusPhrase();
            await dialog.ShowAsync();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // Another dialog (a chat approval, an update question) is on screen; the click can be repeated.
            new AppLogService().Error("The dictionary editor could not be opened.", exception);
        }
        finally
        {
            _editorOpen = false;
        }
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        ContentStack.Padding = MuesliPageMetrics.ContentPadding(width);

        // macOS ViewThatFits: the section's actions drop under the tabs instead of clipping them.
        var compact = width < 640;
        Grid.SetRow(SectionActions, compact ? 1 : 0);
        Grid.SetColumn(SectionActions, compact ? 0 : 1);
        Grid.SetColumnSpan(SectionActions, compact ? 2 : 1);
    }

    /// <summary>Prompt 9: real accessible names for record-backed list containers (<see cref="ListItemAutomationNames"/>).</summary>
    private void NamedListItem_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        ListItemAutomationNames.Apply(args);
}
