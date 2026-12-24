using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record SidebarFolder(MeetingFolderRow Row, int MeetingCount, string AccessibleName)
{
    public string Id => Row.Folder.Id;

    public string Name => Row.Folder.Name;
}

public sealed class MainPageViewModel(WinUiLibraryContext library, WinUiSettingsContext settings)
{
    private readonly HashSet<string> _collapsedFolders = new(StringComparer.Ordinal);
    private WinUiLibrarySnapshot _snapshot = library.ReadSnapshot();

    public MeetingFolderTree Tree { get; private set; } = new([]);

    public IReadOnlyList<SidebarFolder> Folders { get; private set; } = [];

    public int MeetingCount => _snapshot.MeetingCount;

    public string AllMeetingsAccessibleName { get; private set; } = MeetingFolderNames.WholeLibrary;

    public void Refresh()
    {
        _snapshot = library.ReadSnapshot();
        RefreshRows();
    }

    public void RefreshRows()
    {
        var items = MeetingFolderListItem.BuildTree(_snapshot).ToDictionary(item => item.Id, StringComparer.Ordinal);
        Tree = new MeetingFolderTree(_snapshot.Folders, settings.Load().MeetingFolderOrder);
        AllMeetingsAccessibleName = items[""].AccessibleName;
        Folders = Tree.Rows(_collapsedFolders)
            .Select(row => new SidebarFolder(row, items[row.Folder.Id].Count, items[row.Folder.Id].AccessibleName))
            .ToArray();
    }

    public int DirectMeetingCount(string folderId) => _snapshot.Meetings.Count(meeting => meeting.FolderId == folderId);

    public bool SetCollapsed(string folderId, bool collapsed)
    {
        var changed = collapsed ? _collapsedFolders.Add(folderId) : _collapsedFolders.Remove(folderId);
        if (changed) RefreshRows();
        return changed;
    }

    public void RevealFolder(string folderId)
    {
        var revealed = false;
        foreach (var ancestor in Tree.Ancestors(folderId)) revealed |= _collapsedFolders.Remove(ancestor.Id);
        if (revealed) RefreshRows();
    }

    public string CreateFolder(string? parentId)
    {
        var created = library.SaveMeetingFolder(null, MeetingFolderNames.NextNewFolderName(_snapshot.Folders, parentId), parentId);
        if (parentId is not null) _collapsedFolders.Remove(parentId);
        Refresh();
        return created.Id;
    }

    public string? NameProblem(string folderId, string name) =>
        Tree.Find(folderId) is { } folder
            ? MeetingFolderNames.Problem(_snapshot.Folders, folderId, folder.ParentId, name)
            : null;

    public void RenameFolder(string folderId, string name)
    {
        library.SaveMeetingFolder(folderId, name);
        Refresh();
    }

    public string? MoveProblem(string folderId, string? parentId) =>
        Tree.Find(folderId) is { } folder
            ? MeetingFolderNames.Problem(_snapshot.Folders, folderId, parentId, folder.Name)
            : null;

    public void MoveFolder(string folderId, string? parentId)
    {
        library.MoveMeetingFolder(folderId, parentId);
        if (parentId is not null) _collapsedFolders.Remove(parentId);
        Refresh();
    }

    public bool SaveFolderOrder(IReadOnlyList<string>? order)
    {
        if (order is null) return false;
        settings.Save(settings.Load() with { MeetingFolderOrder = order });
        RefreshRows();
        return true;
    }

    public bool DeleteFolder(string folderId)
    {
        var deleted = library.DeleteMeetingFolder(folderId);
        Refresh();
        return deleted;
    }
}
