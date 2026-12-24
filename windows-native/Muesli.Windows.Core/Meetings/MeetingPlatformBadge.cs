namespace Muesli.Windows.Services;

/// <param name="Logo">Packaged logo file under Assets/platforms (no extension), or "" to draw the glyph badge.</param>
public sealed record MeetingPlatformBadge(string Platform, string Glyph, string AccentHex, string ShortLabel, string Logo = "");

/// <summary>
/// Platform badges for the detection prompt.
///
/// Zoom, Google Meet, Teams and Slack show their logo, as in the macOS app and from the same files.
/// The marks belong to their owners and are used only to name the detected platform. Every platform
/// also has a neutral Segoe Fluent glyph, accent colour and short label, drawn when it has no logo.
/// </summary>
public static class MeetingPlatformBadges
{
    public const string Slack = "Slack";

    private static readonly MeetingPlatformBadge Fallback = new("Meeting", "", "#7C8798", "MTG");

    private static readonly Dictionary<string, MeetingPlatformBadge> Badges = new(StringComparer.OrdinalIgnoreCase)
    {
        [MeetingUrlParser.Zoom] = new(MeetingUrlParser.Zoom, "", "#2D8CFF", "ZM", "zoom"),
        [MeetingUrlParser.GoogleMeet] = new(MeetingUrlParser.GoogleMeet, "", "#00897B", "MEET", "google-meet"),
        [MeetingUrlParser.MicrosoftTeams] = new(MeetingUrlParser.MicrosoftTeams, "", "#6264A7", "TEAMS", "teams"),
        [MeetingUrlParser.Webex] = new(MeetingUrlParser.Webex, "", "#00BCEB", "WBX"),
        [MeetingUrlParser.Chime] = new(MeetingUrlParser.Chime, "", "#F90", "CHIME"),
        [MeetingUrlParser.FaceTime] = new(MeetingUrlParser.FaceTime, "", "#34C759", "FT"),
        // Detected from the desktop app only; Slack huddles have no join link Muesli reads.
        [Slack] = new(Slack, "\uE8BD", "#E01E5A", "SLACK", "slack")
    };

    public static MeetingPlatformBadge For(string? platform) =>
        platform is not null && Badges.TryGetValue(platform, out var badge) ? badge : Fallback;

    /// <summary>Every platform the URL parser can recognise must have a distinct badge.</summary>
    public static bool HasBadge(string? platform) =>
        platform is not null && Badges.ContainsKey(platform);
}
