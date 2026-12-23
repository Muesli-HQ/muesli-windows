using Microsoft.UI.Xaml;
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

        var mode = new RadioButtons { MaxColumns = 3, ItemsSource = new[] { "All saved meetings", "Folder", "Specific meetings" }, SelectedIndex = (int)scope.Selection.Kind };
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
                label.Children.Add(Text(MeetingChatFormat.AbbreviatedDateTime(meeting.StartDate), 12, Secondary));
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
        var settings = App.Settings.Load();
        var providers = ChatProviders.Choices(settings);
        var current = providers.FirstOrDefault(item => item.IsCurrent);
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
        flyout.Opened += Overlay_Opened;
        flyout.Closed += Overlay_Closed;
        var panel = new StackPanel { Width = 300, Spacing = 12 };

        var menu = new MenuFlyout();
        foreach (var provider in providers.Where(item => item.IsUsable || item.IsCurrent))
        {
            var item = new RadioMenuFlyoutItem { Text = provider.Name, IsChecked = provider.IsCurrent, GroupName = "ChatProvider" };
            ToolTipService.SetToolTip(item, provider.Disclosure);
            item.Click += (_, _) =>
            {
                flyout.Hide();
                if (!provider.IsCurrent) App.Settings.Save(App.Settings.Load() with { MeetingSummaryProvider = provider.Id });
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var connect = new MenuFlyoutItem { Text = "Connect a provider…" };
        connect.Click += (_, _) => { flyout.Hide(); Shell?.NavigateTo("settings"); };
        menu.Items.Add(connect);
        var picker = new DropDownButton { Content = current?.Name ?? "Choose a provider", Flyout = menu, HorizontalAlignment = HorizontalAlignment.Stretch };
        SetName(picker, "AI provider: " + picker.Content);
        panel.Children.Add(picker);
        if (current is not null)
        {
            panel.Children.Add(Text(current.Disclosure, 11, Secondary));
            // The disclosure above is written for meeting notes.
            panel.Children.Add(Text("Chat also sends your questions, attached files, and the dictations and earlier chats it looks up.", 11, Secondary));
        }

        if (current is { Models.Count: > 0 })
        {
            var models = new ComboBox
            {
                Header = "Model", HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = current.Models.Select(item => item.Label).ToList(),
                SelectedIndex = current.Models.ToList().FindIndex(item => string.Equals(item.Id, current.CurrentModelId, StringComparison.OrdinalIgnoreCase))
            };
            models.SelectionChanged += (_, _) =>
            {
                if (models.SelectedIndex < 0) return;
                flyout.Hide();
                App.Settings.Save(ChatProviders.WithModel(App.Settings.Load(), current.Id, current.Models[models.SelectedIndex].Id));
            };
            panel.Children.Add(models);
        }
        else if (current is { CurrentModelId.Length: > 0 }) panel.Children.Add(Text("Model: " + current.CurrentModelId, 13, Primary));

        var efforts = MeetingSummaryModels.Effort(settings) is null ? [] : ReasoningEffortPolicy.SelectableEfforts(MeetingSummaryModels.PolicyModel(settings)).ToList();
        if (efforts.Count > 1)
        {
            var label = Text("", 12, Secondary);
            var slider = new Slider
            {
                Minimum = 0, Maximum = efforts.Count - 1, StepFrequency = 1, TickFrequency = 1, TickPlacement = TickPlacement.Outside, SnapsTo = SliderSnapsTo.StepValues,
                IsThumbToolTipEnabled = false, Value = Math.Max(0, efforts.IndexOf(MeetingSummaryModels.Effort(settings)!))
            };
            void ShowEffort() { label.Text = "Thinking · " + ReasoningEffortPolicy.Label(efforts[(int)slider.Value]); SetName(slider, label.Text); }
            ShowEffort();
            slider.ValueChanged += (_, _) =>
            {
                ShowEffort();
                var latest = App.Settings.Load();
                if (latest.MeetingSummaryReasoningEffort != efforts[(int)slider.Value]) App.Settings.Save(latest with { MeetingSummaryReasoningEffort = efforts[(int)slider.Value] });
            };
            var thinking = new StackPanel { Spacing = 2 };
            thinking.Children.Add(label);
            thinking.Children.Add(slider);
            panel.Children.Add(thinking);
        }

        var footer = new Grid();
        footer.Children.Add(Text("Shared with meeting summaries", 11, Secondary));
        var open = PlainButton(Text("AI Settings…", 12, Secondary));
        open.HorizontalAlignment = HorizontalAlignment.Right;
        open.Click += (_, _) => { flyout.Hide(); Shell?.NavigateTo("settings"); };
        footer.Children.Add(open);
        panel.Children.Add(footer);
        flyout.Content = panel;
        flyout.ShowAt(ModelButton);
    }
}
