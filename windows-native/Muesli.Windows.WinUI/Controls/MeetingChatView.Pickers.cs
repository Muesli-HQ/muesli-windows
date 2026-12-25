using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Chat;
using Muesli.Windows.Services.Mcp;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Controls;

/// <summary>The meeting context dialog and the model picker.</summary>
public sealed partial class MeetingChatView
{
    /// <summary>macOS MeetingChatScopePicker. Choosing no meeting is allowed: the chat still answers.</summary>
    private async void Scope_Click(object sender, RoutedEventArgs e)
    {
        if (Coordinator is not { } chat) return;
        var scope = chat.LookupScope;
        var folders = App.Library.History.LoadMeetingFolders().OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var selected = scope.Selection.Kind == MeetingChatSelectionKind.Meetings ? scope.Selection.Ids.ToHashSet(StringComparer.Ordinal) : [];

        var mode = new RadioButtons { ItemsSource = new[] { "All saved meetings", "Folder", "Specific meetings" }, SelectedIndex = (int)scope.Selection.Kind };
        SetName(mode, "Meetings this chat can search");
        var folder = new ComboBox
        {
            PlaceholderText = folders.Count == 0 ? "No folders yet" : "Choose a folder", ItemsSource = folders.Select(item => item.Name).ToList(), MinWidth = 260,
            IsEnabled = folders.Count > 0, SelectedIndex = folders.FindIndex(item => item.Id == scope.Selection.FolderId)
        };
        SetName(folder, "Folder");
        var folderPanel = new StackPanel { Spacing = 6 };
        folderPanel.Children.Add(folder);
        folderPanel.Children.Add(Text("This folder only; subfolders are excluded.", 12, Secondary));

        var search = new TextBox { PlaceholderText = "Find meetings by title" };
        SetName(search, "Find meetings by title");
        var count = Text("", 12, Secondary);
        var clear = PlainButton("Clear selection");
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        var countRow = new Grid();
        countRow.Children.Add(count);
        countRow.Children.Add(clear);
        var list = new ListView { SelectionMode = ListViewSelectionMode.None, Height = 220 };
        SetName(list, "Meetings");
        var meetingsPanel = new StackPanel { Spacing = 6 };
        foreach (var element in new UIElement[] { search, countRow, list }) meetingsPanel.Children.Add(element);

        var (earliest, today) = MeetingChatScopePolicy.DateBounds(chat.SourceChoices);
        DateTimeOffset Within(DateTime day) => MeetingChatScopePolicy.StartOfDay(day < earliest ? earliest : day > today ? today : day);
        CalendarDatePicker Day(string header, DateTime day) => new()
        {
            Header = header, MinDate = MeetingChatScopePolicy.StartOfDay(earliest), MaxDate = MeetingChatScopePolicy.StartOfDay(today), Date = Within(day)
        };
        var useDates = new CheckBox { Content = "Date range", IsChecked = scope.StartDate is not null || scope.EndDateExclusive is not null };
        var start = Day("From", scope.StartDate?.ToLocalTime().Date ?? today.AddDays(-6));
        var end = Day("Through", scope.EndDateExclusive?.AddSeconds(-1).ToLocalTime().Date ?? today);
        var dates = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        dates.Children.Add(start);
        dates.Children.Add(end);

        MeetingChatScope Chosen()
        {
            var selection = mode.SelectedIndex switch
            {
                1 => MeetingChatSelection.Folder(folder.SelectedIndex >= 0 ? folders[folder.SelectedIndex].Id : ""),
                2 => MeetingChatSelection.Meetings(selected.Order(StringComparer.Ordinal)),
                _ => MeetingChatSelection.All
            };
            return useDates.IsChecked != true ? new MeetingChatScope(selection) : new MeetingChatScope(selection,
                start.Date is { } from ? MeetingChatScopePolicy.StartOfDay(from.Date) : null, end.Date is { } to ? MeetingChatScopePolicy.StartOfDay(to.Date.AddDays(1)) : null);
        }
        bool Valid()
        {
            folderPanel.Visibility = Show(mode.SelectedIndex == 1);
            meetingsPanel.Visibility = Show(mode.SelectedIndex == 2);
            dates.Visibility = Show(useDates.IsChecked == true);
            count.Text = selected.Count == 0 ? "No meetings selected" : $"{selected.Count} selected";
            clear.IsEnabled = selected.Count > 0;
            return !(mode.SelectedIndex == 1 && folder.SelectedIndex < 0) && MeetingChatScopePolicy.ValidDates(Chosen());
        }
        void Fill(Action changed)
        {
            var query = search.Text.Trim();
            list.ItemsSource = chat.SourceChoices.Where(item => query.Length == 0 || item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).Take(200).Select(meeting =>
            {
                var label = new StackPanel();
                label.Children.Add(Text(meeting.Title, 14, Primary, maxLines: 1));
                label.Children.Add(Text(DateAndTime(meeting.StartDate), 12, Secondary));
                var box = new CheckBox { Content = label, IsChecked = selected.Contains(meeting.Id) };
                SetName(box, meeting.Title);
                box.Checked += (_, _) => { selected.Add(meeting.Id); changed(); };
                box.Unchecked += (_, _) => { selected.Remove(meeting.Id); changed(); };
                return box;
            }).ToList();
        }

        var body = new StackPanel { Spacing = 16, Width = 480 };
        foreach (var element in new UIElement[]
                 {
                     Text("Choose the meetings this conversation can search. Earlier answers keep their original sources.", 13, Secondary),
                     mode, folderPanel, meetingsPanel, useDates, dates
                 }) body.Children.Add(element);
        if (!await AskAsync("Meeting context", new ScrollViewer { Content = body }, "Apply", ContentDialogButton.Primary, Valid, changed =>
            {
                Fill(changed);
                mode.SelectionChanged += (_, _) => changed();
                folder.SelectionChanged += (_, _) => changed();
                useDates.Checked += (_, _) => changed();
                useDates.Unchecked += (_, _) => changed();
                start.DateChanged += (_, _) => changed();
                end.DateChanged += (_, _) => changed();
                search.TextChanged += (_, _) => Fill(changed);
                clear.Click += (_, _) => { selected.Clear(); Fill(changed); changed(); };
            })) return;
        var chosen = Chosen();
        // Applying what a general chat already had does not narrow it to meetings.
        if (!chosen.Equals(chat.LookupScope)) await chat.SetScopeAsync(chosen);
    }

    /// <summary>macOS MeetingChatMCPPicker: the one connection the next message may use.</summary>
    private async void Mcp_Click(object sender, RoutedEventArgs e)
    {
        if (Coordinator is not { } chat) return;
        var session = chat.SelectedSessionId;
        IReadOnlyList<McpConnection> connections;
        try { connections = (await Task.Run(App.McpConnections.Store.Inventory)).Connections.Where(item => item.CanUse).ToList(); }
        catch (Exception exception)
        {
            App.LogMcp("Connections could not be listed. type=" + exception.GetType().Name);
            chat.ErrorMessage = "Your MCP connections could not be read. Try again.";
            return;
        }
        if (!_attached || chat.SelectedSessionId != session) return;
        if (connections.Count == 0 && chat.ComposerMcp is null) { Shell?.OpenSettings("experimental"); return; }
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
        flyout.Opened += Overlay_Opened;
        flyout.Closed += Overlay_Closed;
        var panel = new StackPanel { Width = 290, Spacing = 8 };
        panel.Children.Add(Text("Connection for this message", 14, Primary));
        panel.Children.Add(Text("The model can send tool arguments, including meeting details, to the selected server.", 12, Secondary));
        foreach (var connection in connections)
        {
            var selected = chat.ComposerMcp?.Name == connection.Name;
            var row = Columns("*", "auto");
            var label = new StackPanel { Spacing = 2 };
            label.Children.Add(Text(connection.Name, 13, Primary, maxLines: 1));
            label.Children.Add(Text(connection.Destination, 12, Secondary, maxLines: 1));
            Place(row, 0, label);
            if (selected) Place(row, 1, Icon("\uE73E", 12, Secondary));
            var button = PlainButton(row, stretch: true);
            SetName(button, $"Use {connection.Name}, {connection.Destination}" + (selected ? ", selected" : ""));
            ToolTipService.SetToolTip(button, ToolNames(connection));
            button.Click += (_, _) =>
            {
                flyout.Hide();
                if (Locked || chat.SelectedSessionId != session) return;
                chat.ComposerMcp = new MeetingChatMcpSelection(connection.Name, connection.Revision);
                FocusComposer();
            };
            panel.Children.Add(button);
        }
        var manage = PlainButton(Text("Manage connections…", 12, Secondary));
        manage.Click += (_, _) => { flyout.Hide(); Shell?.OpenSettings("experimental"); };
        panel.Children.Add(manage);
        flyout.Content = new ScrollViewer { MaxHeight = 360, Content = panel };
        flyout.ShowAt(AddButton);
    }

    /// <summary>macOS MeetingChatModelPicker: the provider, model and thinking level shared with meeting summaries.</summary>
    private void Model_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight, FlyoutPresenterStyle = (Style)Resources["ChatFlyoutPresenterStyle"] };
        flyout.Opened += Overlay_Opened;
        flyout.Closed += Overlay_Closed;
        var panel = new StackPanel { Width = 280, Padding = new Thickness(ModelPickerPadding), Spacing = 12 };
        FillModelPicker(panel, flyout);
        flyout.Content = panel;
        flyout.ShowAt(ModelButton);
    }

    private void FillModelPicker(StackPanel panel, Flyout flyout)
    {
        var settings = App.Settings.Load();
        var providers = ChatProviders.Choices(settings);
        var current = providers.FirstOrDefault(item => item.IsCurrent);
        panel.Children.Clear();

        void Apply(Func<MuesliSettings, MuesliSettings> change)
        {
            App.Settings.TrySave(change);
            FillModelPicker(panel, flyout);
        }

        void OpenSettings()
        {
            flyout.Hide();
            OpenAiSettings();
        }

        var heading = Columns("*", "auto");
        var title = Text("Model", 13, Primary);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        Place(heading, 0, title);
        Place(heading, 1, ProviderPicker(providers, current, Apply, OpenSettings));
        panel.Children.Add(heading);

        if (current is { Models.Count: > 0 }) panel.Children.Add(ModelList(current, Apply));
        else if (current is { CurrentModelId.Length: > 0 }) panel.Children.Add(Text(current.CurrentModelId, 13, Primary));
        else panel.Children.Add(Text(current is null ? "Connect a provider to choose a model." : "Choose this provider’s model in AI Settings.", 13, Secondary));

        if (ThinkingSlider(settings) is { } thinking)
        {
            panel.Children.Add(Line());
            panel.Children.Add(thinking);
        }

        panel.Children.Add(Line());
        if (current is not null)
        {
            panel.Children.Add(Text(current.Disclosure, 11, Secondary));
            panel.Children.Add(Text("Chat also sends your questions, attached files, and the dictations and earlier chats it looks up.", 11, Secondary));
        }
        var footer = new Grid();
        footer.Children.Add(Text("Shared with meeting summaries", 11, Secondary));
        var open = PlainButton(Text("AI Settings…", 12, Secondary));
        open.HorizontalAlignment = HorizontalAlignment.Right;
        open.Click += (_, _) => OpenSettings();
        footer.Children.Add(open);
        panel.Children.Add(footer);
    }

    private const double ModelPickerPadding = 12;

    private Border Line() => new() { Height = 1, Margin = new Thickness(-ModelPickerPadding, 0, -ModelPickerPadding, 0), Background = Brush("MuesliBorderBrush") };

    private DropDownButton ProviderPicker(
        IReadOnlyList<ChatProviderChoice> providers, ChatProviderChoice? current, Action<Func<MuesliSettings, MuesliSettings>> apply, Action openSettings)
    {
        var menu = new MenuFlyout();
        foreach (var provider in providers.Where(item => item.IsUsable || item.IsCurrent))
        {
            var item = new RadioMenuFlyoutItem { Text = provider.Name, IsChecked = provider.IsCurrent, GroupName = "ChatProvider" };
            ToolTipService.SetToolTip(item, provider.Disclosure);
            item.Click += (_, _) =>
            {
                if (!provider.IsCurrent) apply(settings => settings with { MeetingSummaryProvider = provider.Id });
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var connect = new MenuFlyoutItem { Text = "Connect a provider…" };
        connect.Click += (_, _) => openSettings();
        menu.Items.Add(connect);
        var transparent = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var picker = new DropDownButton
        {
            Content = Text(current?.Name ?? "Choose a provider", 12, Primary, maxLines: 1), Flyout = menu, MaxWidth = 210,
            Padding = new Thickness(8, 4, 8, 4), Background = transparent, BorderBrush = transparent
        };
        AutomationProperties.SetAutomationId(picker, "ChatProviderPicker");
        SetName(picker, "AI provider: " + (current?.Name ?? "Choose a provider"));
        return picker;
    }

    private ScrollViewer ModelList(ChatProviderChoice provider, Action<Func<MuesliSettings, MuesliSettings>> apply)
    {
        var list = new StackPanel { Spacing = 2 };
        foreach (var (id, label) in provider.Models)
        {
            var selected = string.Equals(id, provider.CurrentModelId, StringComparison.OrdinalIgnoreCase);
            var row = Columns("*", "auto");
            Place(row, 0, Text(label, 13, Primary, maxLines: 1));
            if (selected) Place(row, 1, Icon("\uE73E", 12, Brush("MuesliAccentTextBrush")));
            var button = PlainButton(row, stretch: true);
            button.Padding = new Thickness(8, 6, 8, 6);
            if (selected) button.Background = Brush("MuesliSelectedBrush");
            SetName(button, label + (selected ? ", selected" : ""));
            button.Click += (_, _) => apply(settings => ChatProviders.WithModel(settings, provider.Id, id));
            list.Children.Add(button);
        }
        return new ScrollViewer { MaxHeight = 220, Margin = new Thickness(-8, 0, -8, 0), Content = list };
    }

    private StackPanel? ThinkingSlider(MuesliSettings settings)
    {
        if (MeetingSummaryModels.Effort(settings) is not { } effort) return null;
        var efforts = ReasoningEffortPolicy.SelectableEfforts(MeetingSummaryModels.PolicyModel(settings)).ToList();
        if (efforts.Count < 2) return null;
        var label = Text("", 12, Secondary);
        var slider = new Slider
        {
            Minimum = 0, Maximum = efforts.Count - 1, StepFrequency = 1, TickFrequency = 1, TickPlacement = TickPlacement.Outside, SnapsTo = SliderSnapsTo.StepValues,
            IsThumbToolTipEnabled = false, Value = Math.Max(0, efforts.IndexOf(effort))
        };
        void ShowEffort()
        {
            label.Text = "Thinking · " + ReasoningEffortPolicy.Label(efforts[(int)slider.Value]);
            SetName(slider, label.Text);
        }
        ShowEffort();
        slider.ValueChanged += (_, _) =>
        {
            ShowEffort();
            var chosen = efforts[(int)slider.Value];
            if (App.Settings.Load().MeetingSummaryReasoningEffort != chosen) App.Settings.TrySave(settings => settings with { MeetingSummaryReasoningEffort = chosen });
        };
        return new StackPanel { Spacing = 2, Children = { label, slider } };
    }
}
