using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.ViewModels;
using Windows.System;

namespace Muesli.Windows.WinUI.Pages;

public sealed partial class MeetingTemplatesPage : Page
{
    private const double MaxContentWidth = 960;
    private const string CollapsedGlyph = "\uE76C";
    private const string ExpandedGlyph = "\uE70D";

    public MeetingTemplatesPage()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ViewModel.IsEditorOpen) && ViewModel.IsEditorOpen) ShowEditor();
            if (args.PropertyName == nameof(ViewModel.Icon)) IconPicker.SelectedItem = ViewModel.Icon;
        };
        Loaded += (_, _) =>
        {
            ViewModel.Load();
            ApplyResponsiveLayout(ActualWidth);
        };
        SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width);
    }

    public MeetingTemplatesViewModel ViewModel { get; } = new(App.Library, App.Settings, App.Dialogs);

    public object PickedIcon
    {
        get => ViewModel.Icon;
        set
        {
            if (value is MeetingTemplateIcon icon) ViewModel.Icon = icon;
        }
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        var page = MuesliPageMetrics.ContentPadding(width);
        var side = Math.Max(page.Left, (width - MaxContentWidth) / 2);
        ContentRoot.Padding = new Thickness(side, page.Top, side, page.Bottom);
    }

    private void ShowEditor()
    {
        ShowIconPicker(false);
        DispatcherQueue.TryEnqueue(() => NameBox.Focus(FocusState.Programmatic));
    }

    private void ShowIconPicker(bool visible)
    {
        IconPicker.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        IconChevron.Glyph = visible ? ExpandedGlyph : CollapsedGlyph;
        AutomationProperties.SetHelpText(IconToggle, visible ? "Expanded" : "Collapsed");
    }

    private void IconToggle_Click(object sender, RoutedEventArgs e) => ShowIconPicker(IconPicker.Visibility == Visibility.Collapsed);

    private void IconPicker_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not MeetingTemplateIcon icon) return;
        AutomationProperties.SetName(args.ItemContainer, icon.Label);
        ToolTipService.SetToolTip(args.ItemContainer, icon.Label);
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(MeetingsPage));
    }

    private void EditTemplate_Click(object sender, RoutedEventArgs e) =>
        ViewModel.EditCommand.Execute((sender as FrameworkElement)?.Tag);

    private void DeleteTemplate_Click(object sender, RoutedEventArgs e) =>
        ViewModel.DeleteCommand.Execute((sender as FrameworkElement)?.Tag);

    private void NameBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        PromptBox.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private void SaveAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsEditorOpen) ViewModel.SaveCommand.Execute(null);
        args.Handled = true;
    }

    private void NewAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsBrowsing) ViewModel.CreateCommand.Execute(null);
        args.Handled = true;
    }

    private void CancelAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.IsEditorOpen) return;
        ViewModel.CancelCommand.Execute(null);
        args.Handled = true;
    }
}
