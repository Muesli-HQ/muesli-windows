using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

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
    private const string AllMeetingsGlyph = "\uE81E";
    private const string FolderGlyph = "\uE8B7";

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
            "meetings", MeetingFolderNames.WholeLibrary, AllMeetingsGlyph, ViewModel.MeetingCount, ViewModel.AllMeetingsAccessibleName);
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
            FolderTag(folder.Id), folder.Name, FolderGlyph, folder.MeetingCount, folder.AccessibleName);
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

    private Button CreateFolderButton(string tag, string name, string glyph, int count, string accessibleName)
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
        content.Children.Add(new FontIcon { Glyph = glyph, Style = (Style)Application.Current.Resources["MuesliSidebarIconStyle"] });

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
        menu.Opening += (_, _) => FillFolderMenu(menu, folderId);
        return menu;
    }

    private void FillFolderMenu(MenuFlyout menu, string folderId)
    {
        menu.Items.Clear();
        if (ViewModel.Tree.Find(folderId) is not { } folder) return;

        menu.Items.Add(MenuItem("New Subfolder", () => CreateFolder(folderId)));
        menu.Items.Add(MenuItem("Rename", () => BeginRename(folderId), "F2"));
        if (folder.ParentId is not null)
            menu.Items.Add(MenuItem("Move to Top Level", () => MoveFolder(folderId, null)));

        var targets = ViewModel.Tree.MoveTargets(folderId);
        if (targets.Count > 0)
        {
            var into = new MenuFlyoutSubItem { Text = "Move Into" };
            foreach (var target in targets)
                into.Items.Add(MenuItem(ViewModel.Tree.Path(target.Id), () => MoveFolder(folderId, target.Id)));
            menu.Items.Add(into);
        }

        var up = ViewModel.Tree.MoveAmongSiblings(folderId, -1);
        var down = ViewModel.Tree.MoveAmongSiblings(folderId, 1);
        menu.Items.Add(MenuItem("Move Up", () => SaveFolderOrder(up, folderId), enabled: up is not null));
        menu.Items.Add(MenuItem("Move Down", () => SaveFolderOrder(down, folderId), enabled: down is not null));
        menu.Items.Add(new MenuFlyoutSeparator());
        var delete = MenuItem("Delete", () => RunFolderAction(() => ConfirmDeleteFolderAsync(folderId)), "Del");
        delete.Foreground = Brush("MuesliDestructiveTextBrush");
        menu.Items.Add(delete);
    }

    private static MenuFlyoutItem MenuItem(string text, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (shortcut is not null) item.KeyboardAcceleratorTextOverride = shortcut;
        item.Click += (_, _) => action();
        return item;
    }

    private void CreateMeetingFolder_Click(object sender, RoutedEventArgs e) => CreateFolder(null);

    private void CreateFolder(string? parentId) => RunFolderAction(() =>
    {
        var folderId = ViewModel.CreateFolder(parentId);
        _meetingFoldersExpanded = true;
        _rename = new FolderRename(folderId, ViewModel.Tree.Find(folderId)?.Name ?? MeetingFolderNames.NewFolder);
        ApplyMeetingFoldersVisibility();
        NavigateTo(FolderTag(folderId));
        return Task.CompletedTask;
    });

    private void BeginRename(string folderId)
    {
        if (ViewModel.Tree.Find(folderId) is not { } folder) return;
        _rename = new FolderRename(folderId, folder.Name);
        DrawMeetingFolders();
        RefreshNavigationVisuals();
    }

    private StackPanel CreateRenameEditor(SidebarFolder folder, FolderRename rename)
    {
        var box = new TextBox
        {
            Text = rename.Text,
            PlaceholderText = "Folder name",
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["MuesliSearchTextBoxStyle"]
        };
        AutomationProperties.SetName(box, $"Folder name, {folder.Name}");
        AutomationProperties.SetAutomationId(box, "MeetingFolderNameEditor");
        var problem = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(10, 2, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("MuesliDestructiveTextBrush"),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);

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
                if (ViewModel.NameProblem(folder.Id, box.Text) is not { } message)
                {
                    FinishRename(rename, save: true, restoreFocus: true);
                    return;
                }
                problem.Text = message;
                problem.Visibility = Visibility.Visible;
            }
            else if (args.Key == VirtualKey.Escape)
            {
                args.Handled = true;
                FinishRename(rename, save: false, restoreFocus: true);
            }
        };
        box.LostFocus += (_, _) =>
        {
            if (_drawingFolders || box.ContextFlyout?.IsOpen == true || box.SelectionFlyout?.IsOpen == true) return;
            FinishRename(rename, ViewModel.NameProblem(folder.Id, box.Text) is null, restoreFocus: false);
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

    private void FinishRename(FolderRename rename, bool save, bool restoreFocus)
    {
        if (!ReferenceEquals(rename, _rename)) return;
        _rename = null;
        RunFolderAction(() =>
        {
            var changed = save && ViewModel.Tree.Find(rename.FolderId) is { } folder && folder.Name != rename.Text.Trim();
            if (changed) ViewModel.RenameFolder(rename.FolderId, rename.Text);
            DrawMeetingFolders();
            RefreshNavigationVisuals();
            if (changed) ReloadMeetingsPage();
            if (restoreFocus) FocusFolder(rename.FolderId);
            return Task.CompletedTask;
        });
    }

    private void MoveFolder(string folderId, string? parentId) => RunFolderAction(async () =>
    {
        if (ViewModel.MoveProblem(folderId, parentId) is { } problem)
        {
            await ShowFolderProblemAsync("Folder not moved", problem);
            return;
        }
        ViewModel.MoveFolder(folderId, parentId);
        ShowFolderChange(folderId);
        ReloadMeetingsPage();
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (!ViewModel.DeleteFolder(folderId))
        {
            await ShowFolderProblemAsync("Folder not deleted", $"“{folder.Name}” could not be deleted.");
            return;
        }
        if (_selectedTag == FolderTag(folderId)) Select("meetings");
        DrawMeetingFolders();
        RefreshNavigationVisuals();
        ReloadMeetingsPage();
    }

    private async Task ShowFolderProblemAsync(string title, string message) => await new ContentDialog
    {
        XamlRoot = XamlRoot,
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        CloseButtonText = "OK",
        DefaultButton = ContentDialogButton.Close
    }.ShowAsync();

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

    private void ReloadMeetingsPage()
    {
        if (ContentFrame.Content is Pages.MeetingsPage) Navigate(_selectedTag);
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
