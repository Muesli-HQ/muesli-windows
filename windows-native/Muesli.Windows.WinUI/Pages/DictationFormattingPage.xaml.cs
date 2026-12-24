using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;
using Muesli.Windows.WinUI.Themes;

namespace Muesli.Windows.WinUI.Pages;

/// <summary>
/// macOS DictationFormattingSettingsView (MAC-15). Every change is saved straight to settings, as macOS
/// updateConfig does. An app added here but left on Original is shown until the page closes, never saved.
/// </summary>
public sealed partial class DictationFormattingPage : Page
{
    private const string AppGlyph = "\uECAA";
    private const string DismissGlyph = "\uE711";
    private const double IconSlotSize = 28;
    private const double IconSize = 20;
    private const double StackedRowWidth = 520;
    private readonly List<DictationAppFormattingRule> _pending = [];
    private readonly HashSet<string> _expandedApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _customizedApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Control> _controls = new(StringComparer.Ordinal);
    private IReadOnlyList<(string AppId, string AppName)> _recentApps = [];
    private bool _usageLoaded;
    private bool _usageLoadFailed;
    private bool _stacked;

    public DictationFormattingPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            Reload();
            await LoadUsageAsync();
            Reload();
        };
        SizeChanged += (_, args) =>
        {
            var wasStacked = _stacked;
            ApplyResponsiveLayout(args.NewSize.Width);
            if (IsLoaded && wasStacked != _stacked) Reload();
        };
        ActualThemeChanged += (_, _) => Reload();
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;
        ContentRoot.Padding = MuesliPageMetrics.ContentPadding(width);
        ContentRoot.Width = Math.Min(width, ContentRoot.MaxWidth);
        _stacked = ContentRoot.Width - ContentRoot.Padding.Left - ContentRoot.Padding.Right < StackedRowWidth;
    }

    private static MuesliSettings Settings => App.Settings.Load();

    private static void Save(Func<MuesliSettings, MuesliSettings> change) => App.Settings.Save(change(App.Settings.Load()));

    private void SaveRules(Func<IReadOnlyList<DictationAppFormattingRule>, IReadOnlyList<DictationAppFormattingRule>> change)
    {
        Save(settings => settings with { DictationAppFormattingRules = change(settings.DictationAppFormattingRules) });
        Reload();
    }

    private void Reload()
    {
        var settings = Settings;
        var saved = settings.DictationAppFormattingRules;
        _pending.RemoveAll(pending => saved.Any(rule => IsApp(rule, pending.AppId)));
        var visible = saved.Concat(_pending).ToList();

        _controls.Clear();
        RulesPanel.Children.Clear();
        foreach (var rule in visible) RulesPanel.Children.Add(AppExpander(rule, settings.DictationFormattingTemplates));
        RulesPanel.Visibility = Visible(visible.Count > 0);

        var suggestions = DictationFormattingSuggestion.Ranked(
            _recentApps.Where(app => !DictationFormattingDismissals.Contains(settings.DismissedFormattingSuggestions, app.AppId)), visible);
        SuggestionsList.Children.Clear();
        foreach (var suggestion in suggestions) SuggestionsList.Children.Add(SuggestionRow(suggestion));
        SuggestionsPanel.Visibility = Visible(suggestions.Count > 0);
        EmptyText.Text = _usageLoadFailed
            ? "App usage couldn't be loaded. You can still choose any installed app."
            : "Choose an app to customize its formatting.";
        EmptyText.Visibility = Visible(_usageLoaded && suggestions.Count == 0 && visible.Count == 0);

        TemplatesList.Children.Clear();
        foreach (var template in settings.DictationFormattingTemplates) TemplatesList.Children.Add(TemplateRow(template));
        TemplatesExpander.Header = $"My templates ({settings.DictationFormattingTemplates.Count})";
        TemplatesExpander.Visibility = Visible(settings.DictationFormattingTemplates.Count > 0);
        UseCardColors(TemplatesExpander);
        LiveCaption.Visibility = Visible(DictationAppFormattingRule.ActiveRules(saved).Count > 0);
    }

    private async Task LoadUsageAsync()
    {
        try
        {
            _recentApps = await Task.Run(() =>
            {
                var cutoff = DateTime.Now.AddDays(-30);
                return App.Library.History.LoadDictations()
                    .Where(item => item.AppId is not null && item.Timestamp >= cutoff)
                    .Select(item => (item.AppId!, item.AppName ?? item.AppId!))
                    .ToList();
            });
            _usageLoadFailed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            _usageLoadFailed = true;
        }
        _usageLoaded = true;
    }

    private static bool IsApp(DictationAppFormattingRule rule, string appId) =>
        string.Equals(rule.AppId, appId, StringComparison.OrdinalIgnoreCase);

    private Expander AppExpander(DictationAppFormattingRule rule, IReadOnlyList<DictationFormattingTemplate> saved)
    {
        var templates = DictationFormattingTemplate.BuiltIns.Concat(saved).ToList();
        var selected = DictationFormattingTemplate.Selected(rule, saved);
        var templateName = selected?.Name ?? "Custom";
        var expander = new Expander
        {
            Header = AppHeader(rule, templateName),
            Content = AppControls(rule, templates, selected),
            IsExpanded = _expandedApps.Contains(rule.AppId),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        UseCardColors(expander);
        AutomationProperties.SetName(expander, $"{rule.AppName}: {templateName}");
        expander.Expanding += (_, _) => _expandedApps.Add(rule.AppId);
        expander.Collapsed += (_, _) =>
        {
            _expandedApps.Remove(rule.AppId);
            if (_pending.RemoveAll(pending => IsApp(pending, rule.AppId)) > 0) DispatcherQueue.TryEnqueue(Reload);
        };
        return expander;
    }

    private static Grid AppHeader(DictationAppFormattingRule rule, string templateName)
    {
        var header = Columns(GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto);
        header.Margin = new Thickness(0, 10, 0, 10);
        header.Children.Add(AppIcon(rule.AppId));
        header.Children.Add(InColumn(1, new TextBlock
        {
            Text = rule.AppName,
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        }));
        var template = Secondary(templateName, 13);
        template.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(InColumn(2, template));
        return header;
    }

    private StackPanel AppControls(DictationAppFormattingRule rule, List<DictationFormattingTemplate> templates, DictationFormattingTemplate? selected)
    {
        var names = templates.Select(template => template.Name);
        var templatePicker = Picker($"Template for {rule.AppName}", selected is null ? names.Append("Custom") : names,
            selected is null ? templates.Count : templates.IndexOf(selected));
        templatePicker.SelectionChanged += (_, _) =>
        {
            if (templatePicker.SelectedIndex is var index && index >= 0 && index < templates.Count && templates[index] != selected)
                ApplyTemplate(rule, templates[index], templatePicker);
        };

        var remove = new Button
        {
            Content = "Remove App",
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"],
            Foreground = Brush("MuesliErrorBrush"),
        };
        AutomationProperties.SetName(remove, "Remove formatting for " + rule.AppName);
        remove.Click += (_, _) =>
        {
            _pending.RemoveAll(pending => IsApp(pending, rule.AppId));
            _expandedApps.Remove(rule.AppId);
            _customizedApps.Remove(rule.AppId);
            SaveRules(rules => DictationFormattingEdits.RemoveApp(rules, rule.AppId));
            AddAppButton.Focus(FocusState.Programmatic);
        };

        return new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Row("Template", null, templatePicker),
                Secondary(DictationFormattingTemplate.Describe(rule.Formatting), 12),
                Preview(rule.Formatting),
                StyleExpander(rule),
                remove,
            },
        };
    }

    private Expander StyleExpander(DictationAppFormattingRule rule)
    {
        var casePicker = Picker($"Capitalization in {rule.AppName}", ["Keep capitalization", "All lowercase"],
            rule.Formatting.LetterCase == DictationAppFormatting.Lowercase ? 1 : 0);
        casePicker.SelectionChanged += (_, _) => Update(rule, casePicker, formatting => formatting with
        {
            LetterCase = casePicker.SelectedIndex == 1 ? DictationAppFormatting.Lowercase : DictationAppFormatting.Unchanged,
        });
        var periodPicker = Picker($"Final period in {rule.AppName}", ["Keep final period", "Remove final period"],
            rule.Formatting.FinalPeriod == DictationAppFormatting.Remove ? 1 : 0);
        periodPicker.SelectionChanged += (_, _) => Update(rule, periodPicker, formatting => formatting with
        {
            FinalPeriod = periodPicker.SelectedIndex == 1 ? DictationAppFormatting.Remove : DictationAppFormatting.Keep,
        });
        var saveTemplate = new Button
        {
            Content = "Save as Template…",
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"],
            IsEnabled = !rule.Formatting.IsOriginal,
        };
        saveTemplate.Click += async (_, _) => await SaveTemplateAsync(rule);

        var expander = new Expander
        {
            Header = "Customize style",
            IsExpanded = _customizedApps.Contains(rule.AppId),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    Row("Capitalization", "Lowercase includes names, acronyms and links.", casePicker),
                    Row("Final period", "Removing the final period keeps other punctuation.", periodPicker),
                    saveTemplate,
                },
            },
        };
        UseCardColors(expander);
        AutomationProperties.SetName(expander, $"Customize style for {rule.AppName}");
        expander.Expanding += (_, _) => _customizedApps.Add(rule.AppId);
        expander.Collapsed += (_, _) => _customizedApps.Remove(rule.AppId);
        return expander;
    }

    private static Border Preview(DictationAppFormatting formatting) => new()
    {
        Padding = new Thickness(12),
        CornerRadius = new CornerRadius(8),
        Background = Brush("MuesliBackgroundBrush"),
        Child = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Secondary("Preview", 11),
                new TextBlock { Text = formatting.Apply(DictationFormattingTemplate.PreviewText), FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            },
        },
    };

    private FrameworkElement SuggestionRow(DictationFormattingSuggestion suggestion)
    {
        var grid = Columns(GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto);
        grid.Children.Add(AppIcon(suggestion.AppId));
        grid.Children.Add(InColumn(1, new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = suggestion.AppName, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis },
                Secondary($"{suggestion.Sessions} {(suggestion.Sessions == 1 ? "dictation" : "dictations")}{(suggestion.SuggestsLowercaseChat ? " · Try lowercase chat" : "")}", 12),
            },
        }));
        var customize = new Button
        {
            Content = "Customize",
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(customize, "Customize dictation in " + suggestion.AppName);
        customize.Click += (_, _) => BeginEditing(suggestion.AppId, suggestion.AppName);
        grid.Children.Add(InColumn(2, customize));

        var dismiss = new Button
        {
            Content = new FontIcon { Glyph = DismissGlyph, FontSize = 11, Foreground = Brush("MuesliTextSecondaryBrush") },
            Style = (Style)Application.Current.Resources["MuesliGhostButtonStyle"],
            Padding = new Thickness(8),
            MinWidth = 32,
            MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(dismiss, "Dismiss suggestion");
        AutomationProperties.SetName(dismiss, "Dismiss suggestion for " + suggestion.AppName);
        dismiss.Click += (_, _) =>
        {
            Save(settings => settings with
            {
                DismissedFormattingSuggestions = DictationFormattingDismissals.Add(settings.DismissedFormattingSuggestions, suggestion.AppId),
            });
            Reload();
            AddAppButton.Focus(FocusState.Programmatic);
        };
        grid.Children.Add(InColumn(3, dismiss));
        return grid;
    }

    private FrameworkElement TemplateRow(DictationFormattingTemplate template)
    {
        var grid = Columns(new GridLength(1, GridUnitType.Star), GridLength.Auto);
        grid.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = template.Name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Medium },
                Secondary(template.Formatting.Apply(DictationFormattingTemplate.PreviewText), 12),
            },
        });
        var remove = new Button
        {
            Content = "Remove",
            Style = (Style)Application.Current.Resources["MuesliSecondaryButtonStyle"],
            Foreground = Brush("MuesliErrorBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(remove, "Remove template " + template.Name);
        remove.Click += (_, _) =>
        {
            Save(settings => settings with
            {
                DictationFormattingTemplates = settings.DictationFormattingTemplates.Where(item => item.Id != template.Id).ToList(),
                DictationAppFormattingRules = DictationFormattingEdits.DetachTemplate(settings.DictationAppFormattingRules, template.Id),
            });
            Reload();
        };
        grid.Children.Add(InColumn(1, remove));
        return grid;
    }

    private void BeginEditing(string appId, string name)
    {
        if (!Settings.DictationAppFormattingRules.Any(rule => string.Equals(rule.AppId, appId, StringComparison.OrdinalIgnoreCase)) &&
            !_pending.Any(rule => string.Equals(rule.AppId, appId, StringComparison.OrdinalIgnoreCase)))
            _pending.Add(new DictationAppFormattingRule(appId, name));
        _expandedApps.Add(appId);
        Save(settings => settings with { DictationFormattingSetupDismissed = true });
        Reload();
        FocusAfterReload($"Template for {name}");
    }

    /// <summary>A pending app becomes a saved rule on its first non-Original change.</summary>
    private IReadOnlyList<DictationAppFormattingRule> WithPending(IReadOnlyList<DictationAppFormattingRule> rules, DictationAppFormattingRule rule) =>
        DictationFormattingEdits.AddApp(rules, rule.AppId, rule.AppName);

    private void Update(DictationAppFormattingRule rule, ComboBox source, Func<DictationAppFormatting, DictationAppFormatting> mutate)
    {
        if (mutate(rule.Formatting) == rule.Formatting) return;
        if (mutate(rule.Formatting).IsOriginal) KeepVisible(rule);
        SaveRules(rules => DictationFormattingEdits.Update(WithPending(rules, rule), rule.AppId, mutate));
        FocusAfterReload(AutomationProperties.GetName(source));
    }

    private void ApplyTemplate(DictationAppFormattingRule rule, DictationFormattingTemplate template, ComboBox source)
    {
        if (template.Formatting.IsOriginal) KeepVisible(rule);
        SaveRules(rules => DictationFormattingEdits.ApplyTemplate(WithPending(rules, rule), rule.AppId, template));
        FocusAfterReload(AutomationProperties.GetName(source));
    }

    private void FocusAfterReload(string controlName) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        if (_controls.TryGetValue(controlName, out var control)) control.Focus(FocusState.Programmatic);
    });

    private void KeepVisible(DictationAppFormattingRule rule)
    {
        if (!_pending.Any(pending => pending.AppId == rule.AppId)) _pending.Add(new DictationAppFormattingRule(rule.AppId, rule.AppName));
    }

    private async Task SaveTemplateAsync(DictationAppFormattingRule rule)
    {
        var name = new TextBox { PlaceholderText = "Template name" };
        AutomationProperties.SetName(name, "Template name");
        var error = new TextBlock { Foreground = Brush("MuesliErrorBrush"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeBrushes.CurrentTheme,
            Title = "Save a writing template",
            PrimaryButtonText = "Save Template",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 12,
                Width = 400,
                Children =
                {
                    Secondary("Reuse this style in other apps. Each app keeps its own copy of the formatting.", 13),
                    name,
                    new TextBlock { Text = rule.Formatting.Apply(DictationFormattingTemplate.PreviewText), FontSize = 13, TextWrapping = TextWrapping.Wrap },
                    error,
                },
            },
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = name.Text.Trim().Length > 0;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var settings = Settings;
            var (template, message) = DictationFormattingEdits.SaveTemplate(name.Text, rule, settings.DictationAppFormattingRules, settings.DictationFormattingTemplates);
            if (template is null)
            {
                error.Text = message ?? "";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            Save(current => current with
            {
                DictationFormattingTemplates = [.. current.DictationFormattingTemplates, template],
                DictationAppFormattingRules = current.DictationAppFormattingRules
                    .Select(item => string.Equals(item.AppId, rule.AppId, StringComparison.OrdinalIgnoreCase) ? item with { TemplateId = template.Id } : item)
                    .ToList(),
            });
            // macOS verifySavedDictationFormattingTemplate: confirm the write landed before closing.
            if (!Settings.DictationFormattingTemplates.Contains(template))
            {
                error.Text = "The template couldn't be saved. Try again.";
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
        await dialog.ShowInTurnAsync();
        Reload();
    }

    private async void AddApp_Click(object sender, RoutedEventArgs e)
    {
        var picked = await App.FilePickers.PickOpenFileAsync(new FilePickerRequest("Choose an app for dictation formatting", [".exe"]));
        if (picked is null) return;
        // The id matches what Muesli records for a paste target: the process name.
        var appId = Path.GetFileNameWithoutExtension(picked.Path);
        string? description = null;
        try { description = FileVersionInfo.GetVersionInfo(picked.Path).FileDescription; } catch { /* unreadable: use the file name */ }
        var name = string.IsNullOrWhiteSpace(description) ? appId : description.Trim();
        AppIcons.Remember(new DictationApp(appId, name, picked.Path));
        BeginEditing(appId, name);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(SettingsPage), "dictation");
    }

    private ComboBox Picker(string name, IEnumerable<string> items, int selected)
    {
        var picker = new ComboBox
        {
            ItemsSource = items.ToList(),
            SelectedIndex = selected,
            MinWidth = 200,
            Style = (Style)Application.Current.Resources["MuesliComboBoxStyle"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(picker, name);
        _controls[name] = picker;
        return picker;
    }

    private FrameworkElement Row(string label, string? help, FrameworkElement control)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = label, FontSize = 14 });
        if (help is not null) text.Children.Add(Secondary(help, 12));
        if (_stacked)
        {
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            return new StackPanel { Spacing = 8, Children = { text, control } };
        }

        var grid = Columns(new GridLength(1, GridUnitType.Star), GridLength.Auto);
        grid.Children.Add(text);
        grid.Children.Add(InColumn(1, control));
        return grid;
    }

    private static Grid Columns(params GridLength[] widths)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        return grid;
    }

    private static T InColumn<T>(int column, T element) where T : FrameworkElement
    {
        Grid.SetColumn(element, column);
        return element;
    }

    private static Grid AppIcon(string appId)
    {
        var placeholder = new FontIcon { Glyph = AppGlyph, FontSize = 16, Foreground = Brush("MuesliTextSecondaryBrush") };
        var slot = new Grid { Width = IconSlotSize, Height = IconSlotSize, VerticalAlignment = VerticalAlignment.Center, Children = { placeholder } };
        AutomationProperties.SetAccessibilityView(slot, AccessibilityView.Raw);
        AutomationProperties.SetAccessibilityView(placeholder, AccessibilityView.Raw);
        if (AppIcons.Source(appId) is not BitmapImage icon) return slot;

        placeholder.Visibility = Visible(icon.PixelWidth == 0);
        var image = new Image { Source = icon, Width = IconSize, Height = IconSize };
        image.ImageOpened += (_, _) => placeholder.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAccessibilityView(image, AccessibilityView.Raw);
        slot.Children.Add(image);
        return slot;
    }

    private static void UseCardColors(Expander expander)
    {
        var fill = Brush("MuesliSurfaceBrush");
        var border = Brush("MuesliBorderSoftBrush");
        expander.Resources["ExpanderHeaderBackground"] = fill;
        expander.Resources["ExpanderContentBackground"] = fill;
        expander.Resources["ExpanderHeaderBorderBrush"] = border;
        expander.Resources["ExpanderContentBorderBrush"] = border;
        expander.Background = fill;
        expander.BorderBrush = border;
    }

    private static TextBlock Secondary(string text, double size) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Brush("MuesliTextSecondaryBrush") };

    private static Brush Brush(string key) => ThemeBrushes.Get(key);

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
}
