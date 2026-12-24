namespace Muesli.Windows.Services.Shell;

public sealed record MeetingFolderRow(PersistedMeetingFolder Folder, int Depth, bool HasChildren, bool IsCollapsed);

public sealed class MeetingFolderTree
{
    private readonly IReadOnlyList<PersistedMeetingFolder> _ordered;
    private readonly Dictionary<string, PersistedMeetingFolder> _byId;
    private readonly ILookup<string, PersistedMeetingFolder> _childrenByParent;

    public MeetingFolderTree(IEnumerable<PersistedMeetingFolder> folders, IReadOnlyList<string>? savedOrder = null)
    {
        var source = folders.DistinctBy(folder => folder.Id, StringComparer.Ordinal).ToList();
        _byId = source.ToDictionary(folder => folder.Id, StringComparer.Ordinal);
        var rank = (savedOrder ?? [])
            .Distinct(StringComparer.Ordinal)
            .Select((id, index) => (id, index))
            .ToDictionary(entry => entry.id, entry => entry.index, StringComparer.Ordinal);
        var sorted = source
            .OrderBy(folder => rank.GetValueOrDefault(folder.Id, int.MaxValue))
            .ThenBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _childrenByParent = sorted.ToLookup(ParentKey, StringComparer.Ordinal);
        _ordered = Flatten(sorted);
    }

    public IReadOnlyList<string> Order => _ordered.Select(folder => folder.Id).ToArray();

    public PersistedMeetingFolder? Find(string? id) => id is null ? null : _byId.GetValueOrDefault(id);

    public IReadOnlyList<MeetingFolderRow> Rows(IReadOnlySet<string>? collapsed = null)
    {
        var rows = new List<MeetingFolderRow>();
        foreach (var folder in _ordered)
        {
            var ancestors = Ancestors(folder);
            if (collapsed is not null && ancestors.Any(ancestor => collapsed.Contains(ancestor.Id))) continue;
            var hasChildren = _childrenByParent[folder.Id].Any();
            rows.Add(new MeetingFolderRow(
                folder,
                ancestors.Count,
                hasChildren,
                hasChildren && collapsed is not null && collapsed.Contains(folder.Id)));
        }
        return rows;
    }

    public IReadOnlyList<PersistedMeetingFolder> Ancestors(string id) =>
        Find(id) is { } folder ? Ancestors(folder) : [];

    public string Path(string id) =>
        Find(id) is { } folder
            ? string.Join(" / ", Ancestors(folder).Reverse().Append(folder).Select(part => part.Name))
            : "";

    public IReadOnlySet<string> Subtree(string id) => MeetingFolderHierarchy.Subtree(_ordered, id);

    public IReadOnlyList<PersistedMeetingFolder> MoveTargets(string id)
    {
        if (Find(id) is not { } folder) return [];
        var subtree = Subtree(id);
        return _ordered
            .Where(candidate => !subtree.Contains(candidate.Id) && candidate.Id != folder.ParentId)
            .ToArray();
    }

    public bool CanReorder(string dragged, string target) =>
        dragged != target &&
        Find(dragged) is { } source &&
        Find(target) is { } destination &&
        ParentKey(source) == ParentKey(destination);

    public IReadOnlyList<string>? Reorder(string dragged, string target, bool after)
    {
        if (!CanReorder(dragged, target)) return null;
        var moved = Subtree(dragged);
        var order = Order.Where(id => !moved.Contains(id)).ToList();
        var targetSubtree = Subtree(target);
        var index = after
            ? order.FindLastIndex(targetSubtree.Contains) + 1
            : order.IndexOf(target);
        order.InsertRange(index, Order.Where(moved.Contains));
        return order.SequenceEqual(Order, StringComparer.Ordinal) ? null : order;
    }

    public IReadOnlyList<string>? MoveAmongSiblings(string id, int offset)
    {
        if (Find(id) is not { } folder || offset == 0) return null;
        var siblings = _ordered.Where(candidate => ParentKey(candidate) == ParentKey(folder)).ToList();
        var destination = siblings.IndexOf(folder) + offset;
        return destination < 0 || destination >= siblings.Count
            ? null
            : Reorder(id, siblings[destination].Id, after: offset > 0);
    }

    private string ParentKey(PersistedMeetingFolder folder) =>
        folder.ParentId is { } parent && _byId.ContainsKey(parent) ? parent : "";

    private IReadOnlyList<PersistedMeetingFolder> Ancestors(PersistedMeetingFolder folder)
    {
        var ancestors = new List<PersistedMeetingFolder>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { folder.Id };
        while (folder.ParentId is { } parentId && _byId.TryGetValue(parentId, out var parent) && seen.Add(parentId))
        {
            ancestors.Add(parent);
            folder = parent;
        }
        return ancestors;
    }

    private IReadOnlyList<PersistedMeetingFolder> Flatten(IReadOnlyList<PersistedMeetingFolder> sorted)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PersistedMeetingFolder>();
        void Visit(PersistedMeetingFolder folder)
        {
            if (!visited.Add(folder.Id)) return;
            result.Add(folder);
            foreach (var child in _childrenByParent[folder.Id]) Visit(child);
        }
        foreach (var root in _childrenByParent[""]) Visit(root);
        foreach (var folder in sorted) Visit(folder);
        return result;
    }
}
