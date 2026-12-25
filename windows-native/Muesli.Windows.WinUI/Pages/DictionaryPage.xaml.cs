using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.ViewModels;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class DictionaryPage : Page
{
    private const double StackedToolbarWidth = 640;
    private const double CardCornerRadius = 10;
    private const string BookGlyph = "\uE82D";
    private const string InsertTextGlyph = "\uE8AC";

    public DictionaryPageViewModel ViewModel { get; } = new(App.Library, App.Settings, App.FilePickers, App.Dialogs);

    public DictionaryPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ViewModel.Load();
            ApplyResponsiveLayout(ActualWidth);
            App.Settings.Changed += OnSettingsChanged;
        };
        Unloaded += (_, _) => App.Settings.Changed -= OnSettingsChanged;
        ViewModel.RowRemoved += FocusRowAt;
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    public static Visibility Unless(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static string SectionName(bool showsShortcuts) => showsShortcuts ? "Shortcuts" : "Words";

    public static string EmptyGlyph(bool showsShortcuts) => showsShortcuts ? InsertTextGlyph : BookGlyph;

    public static Thickness RowEdges(bool isFirst, bool isLast) => new(1, isFirst ? 1 : 0, 1, isLast ? 1 : 0);

    public static Thickness RowDivider(bool isFirst) => new(0, isFirst ? 0 : 1, 0, 0);

    public static CornerRadius RowCorners(bool isFirst, bool isLast)
    {
        var top = isFirst ? CardCornerRadius : 0;
        var bottom = isLast ? CardCornerRadius : 0;
        return new CornerRadius(top, top, bottom, bottom);
    }

    /// <summary>A suggestion saved by the correction monitor shows up while this page is open.</summary>
    private void OnSettingsChanged(object? sender, MuesliSettings settings) =>
        DispatcherQueue.TryEnqueue(ViewModel.Reload);

    private void SectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) =>
        ViewModel.SectionIndex = Math.Max(0, sender.Items.IndexOf(sender.SelectedItem));

    private void FocusRowAt(int index)
    {
        if (ViewModel.SectionItems.Count == 0)
        {
            AddEntryButton.Focus(FocusState.Programmatic);
            return;
        }
        EntryList.UpdateLayout();
        var row = EntryList.ContainerFromIndex(Math.Min(index, ViewModel.SectionItems.Count - 1));
        if (row is not null) (FocusManager.FindFirstFocusableElement(row) as Control)?.Focus(FocusState.Programmatic);
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.EditNew();
        await ShowEditorAsync();
    }

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DictionaryListItem item) return;
        ViewModel.EditItem(item);
        await ShowEditorAsync();
    }

    private Task ShowEditorAsync() => new DictionaryEntryDialog(ViewModel, XamlRoot).ShowInTurnAsync();

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        EntryList.Padding = MuesliPageMetrics.ContentPadding(width);
        var stacked = width < StackedToolbarWidth;
        SectionToolbar.RowSpacing = stacked ? 12 : 0;
        Grid.SetRow(SectionActions, stacked ? 1 : 0);
        Grid.SetColumn(SectionActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(SectionActions, stacked ? 2 : 1);
        SectionActions.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    /// <summary>Prompt 9: real accessible names for record-backed list containers (<see cref="ListItemAutomationNames"/>).</summary>
    private void NamedListItem_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        ListItemAutomationNames.Apply(args);
}
