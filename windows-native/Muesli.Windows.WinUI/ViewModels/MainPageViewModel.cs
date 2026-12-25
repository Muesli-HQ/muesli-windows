using Muesli.Windows.Services;
using Muesli.Windows.Services.Persistence;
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
    private IReadOnlyDictionary<string, MeetingFolderListItem> _items = new Dictionary<string, MeetingFolderListItem>();

    public MeetingFolderTree Tree { get; private set; } = new([]);

    public IReadOnlyList<SidebarFolder> Folders { get; private set; } = [];

    public int MeetingCount => _snapshot.MeetingCount;

    public string AllMeetingsAccessibleName { get; private set; } = MeetingFolderActions.AllMeetingsName;

    public void Refresh()
    {
        _snapshot = library.ReadSnapshot();
        RefreshRows();
    }

    public void RefreshRows()
    {
        _items = MeetingFolderListItem.BuildTree(_snapshot).ToDictionary(item => item.Id, StringComparer.Ordinal);
        Tree = new MeetingFolderTree(_snapshot.Folders, settings.Load().MeetingFolderOrder);
        AllMeetingsAccessibleName = _items[""].AccessibleName;
        Folders = Describe(Tree.Rows(_collapsedFolders));
    }

    public IReadOnlyList<SidebarFolder> EveryFolder() => Describe(Tree.Rows());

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
        var created = MeetingFolderActions.Create(library, parentId);
        if (parentId is not null) _collapsedFolders.Remove(parentId);
        Refresh();
        return created.Id;
    }

    public string? RenameFolder(string folderId, string name)
    {
        string? refusal;
        try
        {
            refusal = MeetingFolderActions.Rename(library, folderId, name);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or PersistenceException)
        {
            refusal = "The folder could not be renamed.";
        }
        Refresh();
        return refusal;
    }

    public string? MoveFolder(string folderId, string? parentId)
    {
        var refusal = parentId is null
            ? MeetingFolderActions.MoveToTopLevel(library, folderId)
            : MoveInto(folderId, parentId);
        Refresh();
        return refusal;
    }

    public bool SaveFolderOrder(IReadOnlyList<string>? order)
    {
        if (order is null) return false;
        if (!settings.TrySave(current => current with { MeetingFolderOrder = order })) return false;
        RefreshRows();
        return true;
    }

    public bool DeleteFolder(string folderId)
    {
        var deleted = MeetingFolderActions.Delete(library, folderId);
        Refresh();
        return deleted;
    }

    private string? MoveInto(string folderId, string parentId)
    {
        if (Tree.Find(folderId) is { } folder &&
            MeetingFolderNames.Problem(_snapshot.Folders, folderId, parentId, folder.Name) is { } problem) return problem;
        library.MoveMeetingFolder(folderId, parentId);
        _collapsedFolders.Remove(parentId);
        return null;
    }

    private IReadOnlyList<SidebarFolder> Describe(IEnumerable<MeetingFolderRow> rows) => rows
        .Select(row => new SidebarFolder(row, _items[row.Folder.Id].Count, _items[row.Folder.Id].AccessibleName))
        .ToArray();
}
