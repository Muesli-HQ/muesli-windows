using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.Controls;

public sealed partial class MeetingChatView
{
    private const double PickerWidth = 280;
    private const double PickerListHeight = 232;

    private void RenderModel()
    {
        var settings = App.Settings.Load();
        var provider = MeetingSummaryModels.Provider(settings);
        var model = MeetingSummaryModels.Model(settings);
        var thinking = ThinkingLevel(settings);
        ModelText.Text = provider == SummaryProviderDisclosure.Local ? "Choose a provider" : model.Length > 0 ? model : MeetingChatCoordinator.ProviderLabel(provider);
        ThinkingText.Text = thinking is null ? "" : "\u00B7 " + ReasoningEffortPolicy.Label(thinking);
        ThinkingText.Visibility = Shown(thinking is not null);
        AutomationProperties.SetName(ModelButton, $"AI model: {ModelText.Text} {ThinkingText.Text}".TrimEnd());
    }

    private static bool HasThinkingLevels(string provider) => provider is SummaryProviderDisclosure.ChatGpt or SummaryProviderDisclosure.OpenAI;

    private static string? ThinkingLevel(MuesliSettings settings) => HasThinkingLevels(MeetingSummaryModels.Provider(settings))
        ? ReasoningEffortPolicy.Resolved(MeetingSummaryModels.Model(settings), settings.MeetingSummaryReasoningEffort)
        : null;

    private void Model_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
        flyout.Content = ModelPicker(flyout);
        flyout.ShowAt(ModelButton);
    }

    private StackPanel ModelPicker(Flyout flyout)
    {
        var app = Application.Current.Resources;
        var settings = App.Settings.Load();
        var provider = MeetingSummaryModels.Provider(settings);
        var model = MeetingSummaryModels.Model(settings);
        var panel = new StackPanel { Width = PickerWidth, Spacing = 10 };

        var header = new Grid();
        header.Children.Add(new TextBlock { Text = "Model", Style = Named("ChatStrongTextStyle"), VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(ProviderButton(flyout, settings, provider));
        panel.Children.Add(header);

        var presets = provider == SummaryProviderDisclosure.Local ? [] : SummaryModelPreset.MenuPresets(provider, model);
        if (presets.Count > 0)
        {
            var choices = new StackPanel();
            foreach (var preset in presets) choices.Children.Add(ModelRow(flyout, provider, preset, preset.Id == model));
            panel.Children.Add(new ScrollViewer { MaxHeight = PickerListHeight, Content = choices });
        }
        else
            panel.Children.Add(new TextBlock { Text = _provider.IsReady ? "No model chosen" : _provider.Message, Style = Named("ChatSecondaryTextStyle") });

        if (HasThinkingLevels(provider) && ReasoningEffortPolicy.SelectableEfforts(model) is { Count: > 0 } efforts)
        {
            panel.Children.Add(new Border { Style = Named("ChatDividerStyle") });
            panel.Children.Add(ThinkingSlider(efforts, ThinkingLevel(settings) ?? efforts[0]));
        }

        panel.Children.Add(new Border { Style = Named("ChatDividerStyle") });
        if (provider != SummaryProviderDisclosure.Local)
            panel.Children.Add(new TextBlock { Text = SummaryProviderDisclosure.DisclosureFor(provider, settings.OllamaEndpoint, settings.LmStudioEndpoint, settings.CustomLlmEndpoint), Style = (Style)app["MuesliCaptionStyle"] });
        panel.Children.Add(new TextBlock { Text = "Shared with meeting summaries", Style = (Style)app["MuesliMetadataStyle"] });
        var openSettings = new Button { Content = IconLine("\uE713", "AI settings\u2026"), Style = Named("ChatCaptionButtonStyle"), Margin = new Thickness(-6, 0, 0, 0) };
        openSettings.Click += (_, _) =>
        {
            flyout.Hide();
            OpenSettings();
        };
        panel.Children.Add(openSettings);
        return panel;
    }

    private DropDownButton ProviderButton(Flyout flyout, MuesliSettings settings, string current)
    {
        var menu = new MenuFlyout();
        foreach (var info in SummaryProviderDisclosure.Available)
        {
            if (info.Id == SummaryProviderDisclosure.Local || (info.Id != current && !ProviderStatus(settings with { MeetingSummaryProvider = info.Id }).IsReady)) continue;
            var item = new RadioMenuFlyoutItem { Text = info.DisplayName, GroupName = "MeetingAiProvider", IsChecked = info.Id == current };
            item.Click += (_, _) =>
            {
                if (info.Id == current) return;
                App.Settings.Save(App.Settings.Load() with { MeetingSummaryProvider = info.Id });
                CheckProvider();
                flyout.Content = ModelPicker(flyout);
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var connect = new MenuFlyoutItem { Text = "Connect a provider\u2026" };
        connect.Click += (_, _) =>
        {
            flyout.Hide();
            OpenSettings();
        };
        menu.Items.Add(connect);
        var button = new DropDownButton
        {
            Content = current == SummaryProviderDisclosure.Local ? "No provider" : MeetingChatCoordinator.ProviderLabel(current),
            Flyout = menu, FontSize = 12, Padding = new Thickness(8, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetName(button, "Meeting AI provider");
        return button;
    }

    private Button ModelRow(Flyout flyout, string provider, SummaryModelPreset preset, bool isCurrent)
    {
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.Children.Add(new TextBlock { Text = preset.Label, Style = Named("ChatTextStyle") });
        if (isCurrent) AddTo(content, 1, new FontIcon { Glyph = "\uE73E", Style = Named("ChatAccentIconStyle") });
        var row = new Button { Content = content, Style = Named("ChatRowButtonStyle"), Margin = default };
        AutomationProperties.SetName(row, preset.Label + (isCurrent ? ", selected" : ""));
        row.Click += (_, _) =>
        {
            if (!isCurrent) App.Settings.Save(MeetingSummaryModels.WithModel(App.Settings.Load(), provider, preset.Id));
            flyout.Hide();
        };
        return row;
    }

    private StackPanel ThinkingSlider(IReadOnlyList<string> efforts, string selected)
    {
        var label = new TextBlock { Style = Named("ChatSecondaryTextStyle") };
        var slider = new Slider
        {
            Minimum = 0, Maximum = efforts.Count - 1, StepFrequency = 1, SnapsTo = SliderSnapsTo.StepValues, TickFrequency = 1,
            TickPlacement = TickPlacement.Outside, IsThumbToolTipEnabled = false, Value = Math.Max(0, efforts.ToList().IndexOf(selected))
        };
        Describe();
        slider.ValueChanged += (_, _) =>
        {
            Describe();
            var effort = efforts[(int)slider.Value];
            var latest = App.Settings.Load();
            if (latest.MeetingSummaryReasoningEffort != effort) App.Settings.Save(latest with { MeetingSummaryReasoningEffort = effort });
        };
        return new StackPanel { Spacing = 4, Children = { label, slider } };

        void Describe()
        {
            label.Text = "Thinking \u00B7 " + ReasoningEffortPolicy.Label(efforts[(int)slider.Value]);
            AutomationProperties.SetName(slider, label.Text);
        }
    }
}
