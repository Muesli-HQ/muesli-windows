using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class DictionaryEntryDialog : ContentDialog
{
    private const double AliasRowHeight = 28;
    private const int VisibleAliases = 5;

    public DictionaryEntryDialog(DictionaryPageViewModel viewModel, XamlRoot root)
    {
        ViewModel = viewModel;
        XamlRoot = root;
        RequestedTheme = ThemeBrushes.CurrentTheme;
        InitializeComponent();
        PhraseBox.Loaded += (_, _) =>
        {
            PhraseBox.Focus(FocusState.Programmatic);
            PhraseBox.SelectionStart = PhraseBox.Text.Length;
        };
    }

    public DictionaryPageViewModel ViewModel { get; }

    public double EditorWidth => 372;

    public double AliasListHeight => AliasRowHeight * VisibleAliases;

    public static bool Not(bool value) => !value;

    public static string PercentLabel(double percent) => $"{percent:0}%";

    public static string ThresholdName(string label) => $"Matching threshold, {label}";

    private void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args) => args.Cancel = !ViewModel.SaveEntry();

    private void AddAlias_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.AddAliasCommand.Execute(null);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => AliasBox.Focus(FocusState.Programmatic));
    }

    private void ConfirmAlias_Click(object sender, RoutedEventArgs e) => ConfirmAlias();

    private void DiscardAlias_Click(object sender, RoutedEventArgs e) => DiscardAlias();

    private void AliasBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter) ConfirmAlias();
        else if (e.Key == VirtualKey.Escape) DiscardAlias();
        else return;
        e.Handled = true;
    }

    private void ConfirmAlias()
    {
        if (!ViewModel.CanConfirmAlias) return;
        ViewModel.ConfirmAliasCommand.Execute(null);
        AddAliasButton.Focus(FocusState.Programmatic);
        AliasScroller.UpdateLayout();
        AliasScroller.ChangeView(null, AliasScroller.ScrollableHeight, null);
    }

    private void DiscardAlias()
    {
        ViewModel.DiscardAliasCommand.Execute(null);
        AddAliasButton.Focus(FocusState.Programmatic);
    }

    private void ThresholdBox_LostFocus(object sender, RoutedEventArgs e) => CommitThreshold();

    private void ThresholdBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        CommitThreshold();
        e.Handled = true;
    }

    private void CommitThreshold()
    {
        ViewModel.CommitThreshold(ThresholdBox.Text);
        ThresholdBox.Text = ViewModel.ThresholdText;
    }
}
