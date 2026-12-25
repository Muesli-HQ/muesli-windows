using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.ViewModels;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class ModelsPage : Page
{
    public ModelsPageViewModel ViewModel { get; } = new(App.Models, App.Settings, App.UiDispatcher, App.Dialogs);

    private const double CardSpacing = 12;
    private const double DictationCardSpacing = 24;
    private static string? _nextTab;

    public static void OpenCleanupTabNext() => _nextTab = $"{ModelsPageViewModel.CleanupCategory}";

    public ModelsPage()
    {
        InitializeComponent();
        InitializeCotypist();
        CategoryBar.SelectedItem = CategoryBar.Items.FirstOrDefault(tab => tab.Tag as string == _nextTab) ?? CategoryBar.Items[0];
        _nextTab = null;
        Unloaded += (_, _) => ViewModel.Dispose();
        ViewModel.PropertyChanged += (_, _) => UpdateCategoryState();
        ViewModel.Announced += Announce;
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

    public static ImageSource LogoImage(string path) => new BitmapImage(new Uri($"ms-appx:///Assets/{path}"));

    private void Announce(string message) =>
        FrameworkElementAutomationPeer.CreatePeerForElement(CategoryBar)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent,
            message,
            nameof(ModelsPage));

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SearchText = "";
        ModelSearchBox.Focus(FocusState.Programmatic);
    }

    private void SearchBox_FocusChanged(object sender, RoutedEventArgs e)
    {
        if (ModelSearchBox.FocusState == FocusState.Unfocused) ModelSearchField.ClearValue(Border.BorderBrushProperty);
        else ModelSearchField.BorderBrush = ThemeBrushes.Get("MuesliAccentBrush", ActualTheme);
    }

    /// <summary>Persists a per-model language choice when the user changes the picker.</summary>
    private void ModelOutput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: ModelFamilyCardItem card, SelectedItem: ModelLanguageOption option } combo ||
            !combo.IsLoaded ||
            string.Equals(card.SelectedVariant?.SelectedOutputCode, option.Code, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        ViewModel.SetBodhanOutput(card.SelectedVariant, option.Code);
    }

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

    private void CategoryBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _showCotypist = sender.SelectedItem is SelectorBarItem { Tag: CotypistTabTag };
        if (_showCotypist)
        {
            UpdateCategoryState();
            return;
        }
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
    }

    private void UpdateCategoryState()
    {
        StatusBar.Severity = ViewModel.StatusTone switch
        {
            ModelStatusTone.Error => InfoBarSeverity.Error,
            ModelStatusTone.Success => InfoBarSeverity.Success,
            _ => InfoBarSeverity.Informational
        };
        CotypistPanel.Visibility = _showCotypist ? Visibility.Visible : Visibility.Collapsed;
        if (_showCotypist)
        {
            ModelsPanel.Visibility = CleanupPanel.Visibility = Visibility.Collapsed;
            if (CotypistTab is { } tab && CategoryBar.SelectedItem != tab) CategoryBar.SelectedItem = tab;
            return;
        }
        ModelsPanel.Visibility = ViewModel.IsCleanupCategory ? Visibility.Collapsed : Visibility.Visible;
        var isDictationCatalog = !ViewModel.IsMeetingCategory && !ViewModel.IsSearching;
        ModelsPanel.Spacing = isDictationCatalog ? DictationCardSpacing : CardSpacing;
        ModelList.ItemsPanel = (ItemsPanelTemplate)Resources[isDictationCatalog ? "DictationCardColumnTemplate" : "CardColumnTemplate"];
        CleanupPanel.Visibility = ViewModel.IsCleanupCategory ? Visibility.Visible : Visibility.Collapsed;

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
