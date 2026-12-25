using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.Themes;
using Muesli.Windows.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI;

public sealed partial class MainPage
{
    private const double FolderGroupIndent = 24;
    private const double FolderDepthIndent = 16;
    private const double FolderDisclosureWidth = 22;
    private const int DeepestDrawnFolderLevel = 8;
    private const string FolderDragFormat = "Muesli.MeetingFolder";
    private const string ChevronDown = "\uE96E";
    private const string ChevronRight = "\uE970";
    private const string FolderGlyph = "\uE8B7";
    private const char NestingSpace = '\u2003';

    private readonly List<FolderRowView> _folderRows = [];
    private FolderRename? _rename;
    private string? _draggedFolderId;
    private object? _drawnFolders;
    private bool _drawingFolders;

    public void RefreshMeetingFolders(string? selectedTag = null)
    {
        ViewModel.Refresh();
        if (selectedTag is not null) Select(selectedTag);
        DrawMeetingFolders();
        RefreshNavigationVisuals();
        UpdateDockedChat();
    }

    private static string FolderTag(string folderId) => $"meetings:{folderId}";

    private void DrawMeetingFolders()
    {
        var state = string.Join('\n', ViewModel.Folders
            .Select(folder => $"{folder.Row}|{folder.MeetingCount}|{folder.AccessibleName}")
            .Prepend($"{ViewModel.AllMeetingsAccessibleName}|{_rename?.FolderId}"));
        if (state.Equals(_drawnFolders)) return;

        _drawingFolders = true;
        try
        {
            MeetingChildrenHost.Children.Clear();
            _folderRows.Clear();
            AddRow(CreateAllMeetingsRow());
            foreach (var folder in ViewModel.Folders) AddRow(CreateFolderRow(folder));
            _drawnFolders = state;
        }
        finally
        {
            _drawingFolders = false;
        }

        RevealSelectedRow();
        if (_rename is { } rename) DispatcherQueue.TryEnqueue(() => FocusRename(rename));
    }

    private void AddRow(FolderRowView row)
    {
        _folderRows.Add(row);
        MeetingChildrenHost.Children.Add(row.Container);
    }

    private FolderRowView CreateAllMeetingsRow()
    {
        var button = CreateFolderButton(
            "meetings", Services.MeetingFolderActions.AllMeetingsName, MuesliIcons.Create("MuesliTrayStackIconData"), ViewModel.MeetingCount, ViewModel.AllMeetingsAccessibleName);
        AutomationProperties.SetAutomationId(button, "MeetingFolder_All");
        return new FolderRowView(null, WrapRow(button, 0, null), button);
    }

    private FolderRowView CreateFolderRow(SidebarFolder folder)
    {
        var depth = Math.Min(folder.Row.Depth, DeepestDrawnFolderLevel);
        if (_rename is { } rename && rename.FolderId == folder.Id)
        {
            rename.Editor = CreateRenameEditor(folder, rename);
            return new FolderRowView(folder, WrapRow(rename.Editor, depth, null), null);
        }

        var button = CreateFolderButton(
            FolderTag(folder.Id), folder.Name, new FontIcon { Glyph = FolderGlyph, Style = (Style)Application.Current.Resources["MuesliSidebarIconStyle"] }, folder.MeetingCount, folder.AccessibleName);
        AutomationProperties.SetAutomationId(button, $"MeetingFolder_{folder.Id}");
        AutomationProperties.SetLevel(button, folder.Row.Depth + 1);
        AutomationProperties.SetHelpText(button, "Press F2 to rename, Delete to delete, or open the context menu for more.");
        button.ContextFlyout = CreateFolderMenu(folder.Id);
        button.KeyDown += (_, args) => args.Handled = args.Handled || HandleFolderKey(folder, args.Key);
        button.CanDrag = true;
        button.DragStarting += (_, args) =>
        {
            _draggedFolderId = folder.Id;
            args.AllowedOperations = DataPackageOperation.Move;
            args.Data.SetData(FolderDragFormat, folder.Id);
        };
        button.DropCompleted += (_, _) =>
        {
            _draggedFolderId = null;
            HideReorderMarker();
        };

        var container = WrapRow(button, depth, folder.Row.HasChildren ? CreateDisclosure(folder) : null);
        container.AllowDrop = true;
        container.DragOver += (_, args) => DragOverFolder(folder.Id, container, args);
        container.DragLeave += (_, _) => HideReorderMarker();
        container.Drop += (_, args) => DropOnFolder(folder.Id, container, args);
        return new FolderRowView(folder, container, button);
    }

    private static Grid WrapRow(FrameworkElement content, int depth, Button? disclosure)
    {
        var container = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(FolderGroupIndent + depth * FolderDepthIndent) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(content, 1);
        container.Children.Add(content);
        if (disclosure is not null) container.Children.Add(disclosure);
        return container;
    }

    private Button CreateFolderButton(string tag, string name, IconElement icon, int count, string accessibleName)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["MuesliSidebarChildButtonStyle"],
            Tag = tag
        };
        button.Click += NavButton_Click;
        button.KeyDown += NavButton_KeyDown;
        AutomationProperties.SetName(button, $"Show {accessibleName}");

        var content = new Grid { ColumnSpacing = 12 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 24 });
        content.Children.Add(icon);

        var label = new TextBlock
        {
            Text = name,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.IsTextTrimmedChanged += (_, _) => ToolTipService.SetToolTip(button, label.IsTextTrimmed ? name : null);
        Grid.SetColumn(label, 1);
        content.Children.Add(label);

        var countLabel = new TextBlock
        {
            Text = CompactFolderCount(count),
            Style = (Style)Application.Current.Resources["MuesliSidebarCountStyle"],
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetAccessibilityView(countLabel, AccessibilityView.Raw);
        Grid.SetColumn(countLabel, 2);
        content.Children.Add(countLabel);

        button.Content = content;
        return button;
    }

    private Button CreateDisclosure(SidebarFolder folder)
    {
        var label = folder.Row.IsCollapsed ? "Show subfolders" : "Hide subfolders";
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["MuesliSidebarRowActionButtonStyle"],
            Width = FolderDisclosureWidth,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Right,
            Content = new FontIcon
            {
                Glyph = folder.Row.IsCollapsed ? ChevronRight : ChevronDown,
                FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                FontSize = 9
            }
        };
        AutomationProperties.SetName(button, $"{label} of {folder.Name}");
        AutomationProperties.SetAutomationId(button, $"MeetingFolderChevron_{folder.Id}");
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) =>
        {
            SetFolderCollapsed(folder.Id, !folder.Row.IsCollapsed);
            FindDisclosure(folder.Id)?.Focus(FocusState.Programmatic);
        };
        return button;
    }

    private Button? FindDisclosure(string folderId) =>
        _folderRows.FirstOrDefault(row => row.Folder?.Id == folderId)?.Container.Children
            .OfType<Button>()
            .FirstOrDefault(button => Grid.GetColumn(button) == 0);

    private void SetFolderCollapsed(string folderId, bool collapsed)
    {
        if (!ViewModel.SetCollapsed(folderId, collapsed)) return;
        DrawMeetingFolders();
        RefreshNavigationVisuals();
    }

    private bool HandleFolderKey(SidebarFolder folder, VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.F2:
                BeginRename(folder.Id);
                return true;
            case VirtualKey.Delete:
                RunFolderAction(() => ConfirmDeleteFolderAsync(folder.Id));
                return true;
            case VirtualKey.Right when folder.Row is { HasChildren: true, IsCollapsed: true }:
                SetFolderCollapsed(folder.Id, false);
                FocusFolder(folder.Id);
                return true;
            case VirtualKey.Left when folder.Row is { HasChildren: true, IsCollapsed: false }:
                SetFolderCollapsed(folder.Id, true);
                FocusFolder(folder.Id);
                return true;
            case VirtualKey.Left when folder.Row.Folder.ParentId is { } parentId:
                FocusFolder(parentId);
                return true;
            default:
                return false;
        }
    }

    private void FocusFolder(string folderId) =>
        _folderRows.FirstOrDefault(row => row.Folder?.Id == folderId)?.Button?.Focus(FocusState.Keyboard);

    private MenuFlyout CreateFolderMenu(string folderId)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var item in FolderMenuItems(folderId)) menu.Items.Add(item);
        };
        return menu;
    }

    private IEnumerable<MenuFlyoutItemBase> FolderMenuItems(string folderId)
    {
        if (ViewModel.Tree.Find(folderId) is not { } folder) yield break;
        var hasRowKeys = _compactRail != true;

        yield return MenuItem("New Subfolder", () => CreateFolder(folderId), automationId: "MeetingFolderNewSubfolder");
        yield return MenuItem("Rename", () => BeginRename(folderId), hasRowKeys ? "F2" : null, automationId: "MeetingFolderRename");
        if (folder.ParentId is not null)
            yield return MenuItem("Move to Top Level", () => MoveFolder(folderId, null), automationId: "MeetingFolderMoveToTop");

        var targets = ViewModel.Tree.MoveTargets(folderId);
        if (targets.Count > 0)
        {
            var into = new MenuFlyoutSubItem { Text = "Move Into" };
            AutomationProperties.SetAutomationId(into, "MeetingFolderMoveInto");
            foreach (var target in targets)
                into.Items.Add(MenuItem(ViewModel.Tree.Path(target.Id), () => MoveFolder(folderId, target.Id)));
            yield return into;
        }

        var up = ViewModel.Tree.MoveAmongSiblings(folderId, -1);
        var down = ViewModel.Tree.MoveAmongSiblings(folderId, 1);
        yield return MenuItem("Move Up", () => SaveFolderOrder(up, folderId), enabled: up is not null);
        yield return MenuItem("Move Down", () => SaveFolderOrder(down, folderId), enabled: down is not null);
        yield return new MenuFlyoutSeparator();
        var delete = MenuItem(
            "Delete",
            () => RunFolderAction(() => ConfirmDeleteFolderAsync(folderId)),
            hasRowKeys ? "Del" : null,
            automationId: "MeetingFolderDelete");
        delete.Foreground = Brush("MuesliDestructiveTextBrush");
        yield return delete;
    }

    private void CompactFoldersFlyout_Opening(object? sender, object e)
    {
        var items = CompactFoldersFlyout.Items;
        items.Clear();
        items.Add(MenuItem(Services.MeetingFolderActions.AllMeetingsName, () => NavigateTo("meetings"), automationId: "CompactFolder_All"));
        foreach (var folder in ViewModel.EveryFolder())
        {
            var entry = new MenuFlyoutSubItem
            {
                Text = new string(NestingSpace, Math.Min(folder.Row.Depth, DeepestDrawnFolderLevel)) + folder.Name
            };
            AutomationProperties.SetName(entry, folder.AccessibleName);
            AutomationProperties.SetAutomationId(entry, $"CompactFolder_{folder.Id}");
            entry.Items.Add(MenuItem("Open", () => NavigateTo(FolderTag(folder.Id)), automationId: "CompactFolderOpen"));
            foreach (var item in FolderMenuItems(folder.Id)) entry.Items.Add(item);
            items.Add(entry);
        }
        items.Add(new MenuFlyoutSeparator());
        items.Add(MenuItem("New Folder", () => CreateFolder(null), automationId: "CompactFolderNew"));
    }

    private static MenuFlyoutItem MenuItem(
        string text, Action action, string? shortcut = null, bool enabled = true, string? automationId = null)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        if (automationId is not null) AutomationProperties.SetAutomationId(item, automationId);
        item.Click += (_, _) => action();
        return item;
    }

    private void CreateMeetingFolder_Click(object sender, RoutedEventArgs e) => CreateFolder(null);

    private void CreateFolder(string? parentId) => RunFolderAction(async () =>
    {
        var folderId = ViewModel.CreateFolder(parentId);
        if (_compactRail == true)
        {
            NavigateTo(FolderTag(folderId));
            await RenameInDialogAsync(folderId);
            return;
        }
        _meetingFoldersExpanded = true;
        _rename = new FolderRename(folderId, ViewModel.Tree.Find(folderId)?.Name ?? "");
        ApplyMeetingFoldersVisibility();
        DrawMeetingFolders();
        NavigateTo(FolderTag(folderId));
    });

    private void BeginRename(string folderId)
    {
        if (ViewModel.Tree.Find(folderId) is not { } folder) return;
        if (_compactRail == true)
        {
            RunFolderAction(() => RenameInDialogAsync(folderId));
            return;
        }
        _rename = new FolderRename(folderId, folder.Name);
        DrawMeetingFolders();
        RefreshNavigationVisuals();
    }

    private async Task RenameInDialogAsync(string folderId)
    {
        if (ViewModel.Tree.Find(folderId) is not { } folder) return;
        if (await Pages.FolderNamePrompt.AskAsync(XamlRoot, "Rename Folder", "Choose a name for this folder.", folder.Name, "Save",
                name => ViewModel.RenameFolder(folderId, name)) is null) return;
        DrawMeetingFolders();
        RefreshNavigationVisuals();
        NotifyFoldersChanged();
    }

    private StackPanel CreateRenameEditor(SidebarFolder folder, FolderRename rename)
    {
        var box = new TextBox
        {
            Text = rename.Text,
            PlaceholderText = "Folder name",
            MaxLength = Pages.FolderNamePrompt.LongestName,
            IsSpellCheckEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["MuesliSearchTextBoxStyle"]
        };
        AutomationProperties.SetName(box, $"Folder name, {folder.Name}");
        AutomationProperties.SetAutomationId(box, "MeetingFolderRenameBox");
        var problem = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(10, 2, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("MuesliDestructiveTextBrush"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);
        AutomationProperties.SetAutomationId(problem, "MeetingFolderRenameError");

        box.TextChanged += (_, _) =>
        {
            rename.Text = box.Text;
            problem.Visibility = Visibility.Collapsed;
        };
        box.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                FinishRename(rename, save: true, restoreFocus: true, problem);
            }
            else if (args.Key == VirtualKey.Escape)
            {
                args.Handled = true;
                FinishRename(rename, save: false, restoreFocus: true);
            }
        };
        box.LostFocus += (_, _) =>
        {
            if (_drawingFolders || !ReferenceEquals(rename.Box, box)) return;
            if (box.ContextFlyout?.IsOpen == true || box.SelectionFlyout?.IsOpen == true) return;
            FinishRename(rename, save: true, restoreFocus: false, problem);
        };
        rename.Box = box;

        var line = new Grid { Height = 28, Padding = new Thickness(10, 0, 10, 0), ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(new FontIcon
        {
            Glyph = FolderGlyph,
            Style = (Style)Application.Current.Resources["MuesliSidebarIconStyle"],
            FontSize = 12,
            Foreground = Brush("MuesliAccentTextBrush")
        });
        Grid.SetColumn(box, 1);
        line.Children.Add(box);
        return new StackPanel
        {
            Children =
            {
                new Border { Background = Brush("MuesliSelectedBrush"), CornerRadius = new CornerRadius(6), Child = line },
                problem
            }
        };
    }

    private void FocusRename(FolderRename rename)
    {
        if (!ReferenceEquals(rename, _rename) || rename.Box is not { } box) return;
        box.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5 });
        box.Focus(FocusState.Programmatic);
        if (rename.Selected) return;
        box.SelectAll();
        rename.Selected = true;
    }

    private void FinishRename(FolderRename rename, bool save, bool restoreFocus, TextBlock? problem = null)
    {
        if (!ReferenceEquals(rename, _rename)) return;
        var changed = save && ViewModel.Tree.Find(rename.FolderId)?.Name != rename.Text.Trim();
        var refusal = changed ? ViewModel.RenameFolder(rename.FolderId, rename.Text) : null;
        if (refusal is not null && problem is not null)
        {
            problem.Text = refusal;
            problem.Visibility = Visibility.Visible;
            return;
        }

        _rename = null;
        if (!changed) ViewModel.Refresh();
        DrawMeetingFolders();
        RefreshNavigationVisuals();
        if (changed && refusal is null) NotifyFoldersChanged();
        if (restoreFocus) FocusFolder(rename.FolderId);
    }

    private void MoveFolder(string folderId, string? parentId) => RunFolderAction(async () =>
    {
        if (ViewModel.MoveFolder(folderId, parentId) is { } refusal)
        {
            await ShowFolderProblemAsync("Folder not moved", refusal);
            return;
        }
        ShowFolderChange(folderId);
        NotifyFoldersChanged();
    });

    private void SaveFolderOrder(IReadOnlyList<string>? order, string folderId)
    {
        if (ViewModel.SaveFolderOrder(order)) ShowFolderChange(folderId);
    }

    private void ShowFolderChange(string folderId)
    {
        ViewModel.RevealFolder(folderId);
        DrawMeetingFolders();
        RefreshNavigationVisuals();
        FocusFolder(folderId);
    }

    private async Task ConfirmDeleteFolderAsync(string folderId)
    {
        if (ViewModel.Tree.Find(folderId) is not { } folder) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = Themes.ThemeBrushes.CurrentTheme,
            Title = $"Delete “{folder.Name}”?",
            Content = new TextBlock
            {
                Text = MeetingFolderNames.DeletionMessage(ViewModel.DirectMeetingCount(folderId)),
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "Delete",
            PrimaryButtonStyle = (Style)Application.Current.Resources["MuesliDestructiveButtonStyle"],
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowInTurnAsync() != ContentDialogResult.Primary) return;

        if (!ViewModel.DeleteFolder(folderId))
        {
            await ShowFolderProblemAsync("Folder not deleted", $"“{folder.Name}” could not be deleted.");
            return;
        }
        var wasSelected = _selectedTag == FolderTag(folderId);
        if (wasSelected) Select("meetings");
        DrawMeetingFolders();
        RefreshNavigationVisuals();
        if (wasSelected && ContentFrame.Content is Pages.MeetingsPage) Navigate("meetings");
        else NotifyFoldersChanged();
    }

    private async Task ShowFolderProblemAsync(string title, string message) => await new ContentDialog
    {
        XamlRoot = XamlRoot,
        RequestedTheme = Themes.ThemeBrushes.CurrentTheme,
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        CloseButtonText = "OK",
        DefaultButton = ContentDialogButton.Close
    }.ShowInTurnAsync();

    private async void RunFolderAction(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            RefreshMeetingFolders();
            await ShowFolderProblemAsync("Folder not changed", exception.Message);
        }
    }

    private void NotifyFoldersChanged()
    {
        if (ContentFrame.Content is Pages.MeetingsPage page) page.ViewModel.RefreshCommand.Execute(null);
        else if (ContentFrame.Content is Pages.MeetingDetailPage detail) detail.ViewModel.RefreshFolders();
    }

    private void DragOverFolder(string folderId, FrameworkElement row, DragEventArgs args)
    {
        if (_draggedFolderId is not { } dragged) return;
        args.Handled = true;
        if (!ViewModel.Tree.CanReorder(dragged, folderId))
        {
            args.AcceptedOperation = DataPackageOperation.None;
            HideReorderMarker();
            return;
        }
        AcceptReorder(args);
        var after = IsLowerHalf(row, args);
        ShowReorderMarker(after ? LastVisibleRow(folderId) : row, after);
    }

    private FrameworkElement LastVisibleRow(string folderId)
    {
        var subtree = ViewModel.Tree.Subtree(folderId);
        return _folderRows.Last(row => row.Folder is { } folder && subtree.Contains(folder.Id)).Container;
    }

    private void DropOnFolder(string folderId, FrameworkElement row, DragEventArgs args)
    {
        if (_draggedFolderId is not { } dragged) return;
        args.Handled = true;
        HideReorderMarker();
        SaveFolderOrder(ViewModel.Tree.Reorder(dragged, folderId, IsLowerHalf(row, args)), dragged);
    }

    internal static string CompactFolderCount(int count) => count switch
    {
        < 1000 => count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        < 10000 => (Math.Floor(count / 100d) / 10).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "k",
        _ => (count / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture) + "k"
    };

    private sealed record FolderRowView(SidebarFolder? Folder, Grid Container, Button? Button);

    private sealed class FolderRename(string folderId, string text)
    {
        public string FolderId { get; } = folderId;

        public string Text { get; set; } = text;

        public FrameworkElement? Editor { get; set; }

        public TextBox? Box { get; set; }

        public bool Selected { get; set; }
    }
}
