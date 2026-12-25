using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.Pages;

/// <summary>The macOS "New Folder" / rename alert: a title, a message and a "Folder name" field.</summary>
internal static class FolderNamePrompt
{
    public const int LongestName = 80;

    /// <summary>The trimmed name, or null when cancelled or left blank.</summary>
    public static async Task<string?> AskAsync(XamlRoot root, string title, string message, string initial, string primary = "Create",
        Func<string, string?>? problemWith = null)
    {
        var box = new TextBox { PlaceholderText = "Folder name", Text = initial, MaxLength = LongestName, IsSpellCheckEnabled = false };
        var problem = new TextBlock
        {
            Style = (Style)Application.Current.Resources["MuesliCaptionStyle"],
            Foreground = Themes.ThemeBrushes.Get("MuesliDestructiveTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(problem, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        box.TextChanged += (_, _) => problem.Visibility = Visibility.Collapsed;
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = Themes.ThemeBrushes.CurrentTheme,
            Title = title,
            Content = new StackPanel
            {
                Spacing = 12,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, box, problem }
            },
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (problemWith?.Invoke(box.Text) is not { } reason) return;
            args.Cancel = true;
            problem.Text = reason;
            problem.Visibility = Visibility.Visible;
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, "Folder name");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, "MeetingFolderRenameBox");
        if (await dialog.ShowInTurnAsync() != ContentDialogResult.Primary) return null;
        var name = box.Text.Trim();
        return name.Length == 0 ? null : name;
    }
}

/// <summary>
/// The macOS folder popover: every folder by its path with a check on the current one, then
/// New Folder.... The list row adds an Unfiled entry; the detail pill instead clears the folder
/// when the checked one is chosen again.
/// </summary>
internal static class MeetingFolderMenu
{
    public static void Show(FrameworkElement anchor, string? currentFolderId, bool includeUnfiled,
        Action<string?> move, Action<string> createAndMove)
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };
        if (includeUnfiled)
        {
            var unfiled = new ToggleMenuFlyoutItem { Text = "Unfiled", IsChecked = currentFolderId is null, Icon = Themes.MuesliIcons.Create("MuesliTrayIconData") };
            unfiled.Click += (_, _) => move(null);
            menu.Items.Add(unfiled);
        }
        var stored = App.Library.History.LoadMeetingFolders();
        var folders = MeetingFolderHierarchy.Flatten(stored).Select(node => node.Folder).ToList();
        var parents = stored.Select(folder => folder.ParentId).ToHashSet();
        if (includeUnfiled && folders.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var folder in folders)
        {
            var target = folder.Id;
            var current = currentFolderId == target;
            var item = new ToggleMenuFlyoutItem
            {
                Text = ViewModels.MeetingsPageViewModel.FolderPath(stored, target) ?? folder.Name,
                IsChecked = current,
                Icon = new FontIcon { Glyph = parents.Contains(target) ? "\uE8D5" : "\uE8B7" }
            };
            item.Click += (_, _) => move(current && !includeUnfiled ? null : target);
            menu.Items.Add(item);
        }
        if (folders.Count > 0 || includeUnfiled) menu.Items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutItem { Text = "New Folder...", Icon = new FontIcon { Glyph = "" } };
        create.Click += async (_, _) =>
        {
            if (await FolderNamePrompt.AskAsync(anchor.XamlRoot, "New Folder", "Create a new folder and move this meeting into it.", "",
                    problemWith: name => MeetingFolderNames.Problem(stored, null, null, name)) is { } name)
                createAndMove(name);
        };
        menu.Items.Add(create);
        menu.ShowAt(anchor);
    }
}
