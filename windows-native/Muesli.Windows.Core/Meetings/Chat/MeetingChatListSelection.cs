namespace Muesli.Windows.Services;

public sealed class MeetingChatListSelection
{
    private readonly HashSet<Guid> _selected = [];
    private Guid? _anchor;

    public bool IsSelecting { get; private set; }
    public IReadOnlyCollection<Guid> Selected => _selected;

    public bool Contains(Guid id) => _selected.Contains(id);

    public bool Click(Guid id, bool control, bool shift, IReadOnlyList<Guid> order, Func<Guid, bool> isPending)
    {
        if (!IsSelecting && !control && !shift) return true;
        IsSelecting = true;
        if (shift && _anchor is { } anchor && Range(anchor, id, order) is { } range)
        {
            if (!control) _selected.Clear();
            _selected.UnionWith(range.Where(item => !isPending(item)));
            return false;
        }
        if (!_selected.Add(id)) _selected.Remove(id);
        _anchor = id;
        return false;
    }

    public void Toggle()
    {
        IsSelecting = !IsSelecting;
        Clear();
    }

    public void End()
    {
        IsSelecting = false;
        Clear();
    }

    public void Keep(IReadOnlyCollection<Guid> ids)
    {
        var hadSelection = _selected.Count > 0;
        _selected.IntersectWith(ids);
        if (_anchor is { } anchor && !ids.Contains(anchor)) _anchor = null;
        if (ids.Count == 0 || (hadSelection && _selected.Count == 0)) IsSelecting = false;
    }

    public IReadOnlyCollection<Guid> Targets(Guid id) => _selected.Contains(id) ? _selected.ToList() : [id];

    private void Clear()
    {
        _selected.Clear();
        _anchor = null;
    }

    private static IEnumerable<Guid>? Range(Guid from, Guid to, IReadOnlyList<Guid> order)
    {
        var ids = order.ToList();
        int start = ids.IndexOf(from), end = ids.IndexOf(to);
        return start < 0 || end < 0 ? null : ids.GetRange(Math.Min(start, end), Math.Abs(end - start) + 1);
    }
}
