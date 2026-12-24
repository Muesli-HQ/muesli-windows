namespace Muesli.Windows.Services;

public static class MeetingSourceKey
{
    public const string UnknownPlatform = "meeting";

    private sealed record Parts(string Platform, string App, string Identity)
    {
        public bool HasRoom => !Identity.All(char.IsAsciiDigit);
        public bool NamesPlatform => !Platform.Equals(UnknownPlatform, StringComparison.OrdinalIgnoreCase);
    }

    public static string For(string platform, string app, string identity) =>
        $"{platform}|{app}|{identity}".ToLowerInvariant();

    public static bool HasRoom(string? key) => Split(key) is { HasRoom: true };

    public static bool IsSameMeeting(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }
        if (left.Equals(right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return Split(left) is { } a && Split(right) is { } b &&
               a.App.Equals(b.App, StringComparison.OrdinalIgnoreCase) &&
               !(a.HasRoom && b.HasRoom) &&
               !(a.NamesPlatform && b.NamesPlatform && !a.Platform.Equals(b.Platform, StringComparison.OrdinalIgnoreCase));
    }

    private static Parts? Split(string? key) =>
        key?.Split('|', 3) is [{ Length: > 0 } platform, { Length: > 0 } app, { Length: > 0 } identity]
            ? new Parts(platform, app, identity)
            : null;
}
