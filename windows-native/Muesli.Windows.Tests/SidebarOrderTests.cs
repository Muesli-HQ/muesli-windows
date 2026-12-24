using System.IO;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class SidebarOrderTests
{
    [Fact]
    public void Default_order_matches_macOS() =>
        Assert.Equal(["timeline", "dictations", "meetings", "chat", "dictionary"], SidebarOrder.Resolve(""));

    [Fact]
    public void Saved_order_drops_unknown_and_duplicate_entries_and_appends_new_ones() =>
        Assert.Equal(
            ["meetings", "timeline", "dictations", "chat", "dictionary"],
            SidebarOrder.Resolve("meetings, vidshots,meetings,timeline"));

    [Fact]
    public void Chat_keeps_its_place_in_an_order_saved_under_its_old_name() =>
        Assert.Equal(
            ["chat", "meetings", "timeline", "dictations", "dictionary"],
            SidebarOrder.Resolve("askmeetings,meetings,timeline,dictations,dictionary"));

    [Fact]
    public void Choices_saved_by_the_previous_settings_schema_are_kept()
    {
        using var directory = new TestDirectory();
        var path = Path.Combine(directory.Path, "windows-settings.json");
        File.WriteAllText(path, """
            {"schemaVersion":1,"data":{"schemaVersion":11,"sidebarOrder":"askmeetings,timeline","sidebarWidth":320,
            "meetingFolderOrder":["b","a"],"seenNewFeatures":["chat"],"geminiModel":"g","geminiDictationModel":"d",
            "retainLongDictationAudio":true,"dictationAudioThresholdMinutes":7,
            "useVocabularyInMeetings":false}}
            """);

        new SettingsStore(path, new InMemorySecretStore()).Load();
        var settings = new SettingsStore(path, new InMemorySecretStore()).Load();

        Assert.Equal(MuesliSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal(["chat", "timeline", "dictations", "meetings", "dictionary"], SidebarOrder.Resolve(settings.SidebarOrder));
        Assert.Equal(320, settings.SidebarWidth);
        Assert.Equal(["b", "a"], settings.MeetingFolderOrder);
        Assert.Equal(["chat"], settings.SeenNewFeatures);
        Assert.Equal("g", settings.GeminiModel);
        Assert.Equal("d", settings.GeminiDictationModel);
        Assert.True(settings.RetainLongDictationAudio);
        Assert.Equal(7, settings.DictationAudioThresholdMinutes);
        Assert.False(settings.UseVocabularyInMeetings);
    }

    [Fact]
    public void Move_steps_one_place_and_stops_at_the_ends()
    {
        Assert.Equal("dictations,timeline,meetings,chat,dictionary", SidebarOrder.Move("", "dictations", -1));
        Assert.Equal("", SidebarOrder.Move("", "timeline", -1));
        Assert.Equal("", SidebarOrder.Move("", "dictionary", 1));
        Assert.Equal("", SidebarOrder.Move("", "models", 1));
    }

    [Theory]
    [InlineData("timeline", "chat", true, "dictations,meetings,chat,timeline,dictionary")]
    [InlineData("dictionary", "timeline", false, "dictionary,timeline,dictations,meetings,chat")]
    [InlineData("meetings", "meetings", true, "")]
    [InlineData("settings", "timeline", true, "")]
    public void Dropping_inserts_beside_the_target(string dragged, string target, bool after, string expected) =>
        Assert.Equal(expected, SidebarOrder.Insert("", dragged, target, after));
}
