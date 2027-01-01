using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class ModelsPage : Page
{
    public ModelsPageViewModel ViewModel { get; } = new(App.Models, App.Settings, App.UiDispatcher, App.Dialogs);

    public ModelsPage()
    {
        InitializeComponent();
        Unloaded += (_, _) => ViewModel.Dispose();
        ViewModel.PropertyChanged += (_, _) => UpdateCategoryState();
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            UpdateCategoryState();
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvertBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Persists a per-model language choice when the user changes the picker.</summary>
    private void ModelLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: ModelFamilyCardItem card, SelectedItem: ModelLanguageOption option } combo)
        {
            return;
        }

        // Ignore the selection the template sets while binding the persisted value.
        if (!combo.IsLoaded) return;
        if (string.Equals(card.SelectedVariant?.SelectedLanguageCode, option.Code, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ViewModel.SetLanguage(card.SelectedVariant, option.Code);
    }

    /// <summary>Escape clears the search. In an empty field it is left to the page.</summary>
    private void ModelSearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != global::Windows.System.VirtualKey.Escape || !ViewModel.HasSearchText) return;
        ViewModel.ClearSearchCommand.Execute(null);
        e.Handled = true;
    }

    private void ClearModelSearch_Click(object sender, RoutedEventArgs e)
    {
        // Both clear buttons disappear with the search, so typing continues in the field.
        ModelSearchBox.Focus(FocusState.Programmatic);
        ViewModel.ClearSearchCommand.Execute(null);
    }

    private void CategoryBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem { Tag: string tag } && int.TryParse(tag, out var index))
        {
            ViewModel.CategoryIndex = index;
            UpdateCategoryState();
        }
    }

    /// <summary>
    /// Gutters follow the frozen page tokens in <see cref="MuesliPageMetrics"/>. The column fills
    /// the page up to its cap, so switching category never resizes the cards to their text.
    /// </summary>
    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        ContentStack.Padding = MuesliPageMetrics.ContentPadding(width);
        ContentStack.Width = Math.Min(width, ContentStack.MaxWidth);
    }

    private void UpdateCategoryState()
    {
        StatusBar.Severity = ViewModel.StatusTone switch
        {
            ModelStatusTone.Error => InfoBarSeverity.Error,
            ModelStatusTone.Success => InfoBarSeverity.Success,
            _ => InfoBarSeverity.Informational
        };
        ModelsPanel.Visibility = ViewModel.IsCleanupCategory ? Visibility.Collapsed : Visibility.Visible;
        CleanupPanel.Visibility = ViewModel.IsCleanupCategory ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = BoolToVisibility(ViewModel.HasNoModels);
        ModelList.Visibility = !ViewModel.IsCleanupCategory && ViewModel.HasItems
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (CategoryBar.Items.Count == 0)
        {
            return;
        }

        var desired = Math.Clamp(ViewModel.CategoryIndex, 0, CategoryBar.Items.Count - 1);
        if (CategoryBar.SelectedItem != CategoryBar.Items[desired])
        {
            CategoryBar.SelectedItem = CategoryBar.Items[desired];
        }
    }
}
