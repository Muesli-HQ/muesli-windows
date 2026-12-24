namespace Muesli.Windows.Services.Shell;

public static class SidebarOrder
{
    public const string Timeline = "timeline";
    public const string Dictations = "dictations";
    public const string Meetings = "meetings";
    public const string Chat = "chat";
    public const string Vocabulary = "dictionary";
    private const string ChatBeforeRename = "askmeetings";

    public static IReadOnlyList<string> Defaults { get; } = [Timeline, Dictations, Meetings, Chat, Vocabulary];

    public static IReadOnlyList<string> Resolve(string? saved)
    {
        var known = (saved ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => id == ChatBeforeRename ? Chat : id)
            .Where(id => Defaults.Contains(id, StringComparer.Ordinal));
        return known.Concat(Defaults).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static string Encode(IEnumerable<string> order) => string.Join(',', order);

    public static string Move(string? saved, string id, int offset)
    {
        var order = Resolve(saved).ToList();
        var source = order.IndexOf(id);
        var destination = source + offset;
        if (source < 0 || destination < 0 || destination >= order.Count || offset == 0) return saved ?? "";
        order.RemoveAt(source);
        order.Insert(destination, id);
        return Encode(order);
    }

    public static string Insert(string? saved, string id, string target, bool after)
    {
        var order = Resolve(saved).ToList();
        if (id == target || !order.Contains(id) || !order.Contains(target)) return saved ?? "";
        order.Remove(id);
        order.Insert(order.IndexOf(target) + (after ? 1 : 0), id);
        return Encode(order);
    }
}
