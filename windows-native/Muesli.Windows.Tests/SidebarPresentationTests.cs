using System.IO;
using Muesli.Windows.Services;
using Muesli.Windows.Services.Shell;
using Xunit;

namespace Muesli.Windows.Tests;

public sealed class SidebarPresentationTests
{
    private static SidebarPresentation Wide(double saved = SidebarPresentation.DefaultExpandedWidth)
    {
        var sidebar = new SidebarPresentation(saved);
        sidebar.UpdateContainerWidth(1280);
        return sidebar;
    }

    [Theory]
    [InlineData(300, 300)]
    [InlineData(100, 240)]
    [InlineData(900, 480)]
    [InlineData(double.NaN, 240)]
    public void Saved_width_is_restored_within_limits(double saved, double expected) =>
        Assert.Equal(expected, Wide(saved).DisplayedWidth);

    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(0, 8, false, false)]
    [InlineData(0, 40, false, true)]
    [InlineData(20, 40, true, true)]
    [InlineData(40, 40, true, false)]
    public void The_list_fades_only_where_more_rows_are_hidden(double offset, double scrollable, bool above, bool below) =>
        Assert.Equal(new ScrollEdges(above, below), ScrollEdges.At(offset, scrollable));

    [Fact]
    public void Dragging_the_edge_commits_the_new_width()
    {
        var sidebar = Wide();
        sidebar.UpdateDrag(60);
        Assert.True(sidebar.IsDragging);
        Assert.Equal(300, sidebar.DisplayedWidth);
        Assert.Equal(240, sidebar.PreferredWidth);

        Assert.True(sidebar.EndDrag(60));
        Assert.Equal(300, sidebar.PreferredWidth);
        Assert.False(sidebar.IsDragging);
    }

    [Fact]
    public void Dragging_past_the_narrow_edge_collapses_and_keeps_the_saved_width()
    {
        var sidebar = Wide(320);
        sidebar.UpdateDrag(-159);
        Assert.False(sidebar.IsCollapsed);
        sidebar.UpdateDrag(-161);
        Assert.True(sidebar.IsCollapsed);
        Assert.Equal(SidebarPresentation.CollapsedWidth, sidebar.DisplayedWidth);

        Assert.False(sidebar.EndDrag(-161));
        Assert.True(sidebar.IsCollapsed);
        sidebar.Toggle();
        Assert.Equal(320, sidebar.DisplayedWidth);
    }

    [Fact]
    public void Dragging_right_from_the_rail_expands_to_the_saved_width_then_beyond()
    {
        var sidebar = Wide(300);
        sidebar.Toggle();
        sidebar.UpdateDrag(80);
        Assert.True(sidebar.IsCollapsed);
        sidebar.UpdateDrag(100);
        Assert.Equal(300, sidebar.DisplayedWidth);
        Assert.True(sidebar.EndDrag(282));
        Assert.Equal(350, sidebar.PreferredWidth);
    }

    [Fact]
    public void Cancelling_a_drag_restores_the_previous_state()
    {
        var sidebar = Wide(300);
        sidebar.UpdateDrag(-250);
        sidebar.CancelDrag();
        Assert.False(sidebar.IsCollapsed);
        Assert.Equal(300, sidebar.DisplayedWidth);
    }

    [Fact]
    public void Narrow_windows_start_collapsed_can_be_expanded_and_never_change_the_wide_choice()
    {
        var sidebar = Wide(480);
        sidebar.UpdateContainerWidth(700);
        Assert.True(sidebar.IsCollapsed);
        sidebar.Toggle();
        Assert.False(sidebar.IsCollapsed);
        Assert.Equal(700 - SidebarPresentation.MinimumDetailAndDividerWidth, sidebar.DisplayedWidth);
        Assert.Equal(480, sidebar.PreferredWidth);

        sidebar.UpdateContainerWidth(1280);
        Assert.Equal(480, sidebar.DisplayedWidth);
        sidebar.UpdateContainerWidth(700);
        Assert.True(sidebar.IsCollapsed);
    }

    [Fact]
    public void Keyboard_steps_resize_and_expand_the_rail()
    {
        var sidebar = Wide();
        Assert.False(sidebar.Adjust(-20));
        Assert.True(sidebar.Adjust(20));
        Assert.Equal(260, sidebar.PreferredWidth);
        sidebar.Toggle();
        Assert.False(sidebar.Adjust(20));
        Assert.False(sidebar.IsCollapsed);
        Assert.Equal(260, sidebar.DisplayedWidth);
    }

    [Fact]
    public void Sidebar_settings_round_trip_and_default_for_older_files()
    {
        var directory = Directory.CreateTempSubdirectory("muesli-sidebar-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(path, "{}");
            var store = new SettingsStore(path, new InMemorySecretStore());
            var loaded = store.Load();
            Assert.Equal("", loaded.SidebarOrder);
            Assert.Equal(240, loaded.SidebarWidth);
            Assert.Empty(loaded.MeetingFolderOrder);
            Assert.True(NewFeatures.IsNew(loaded, NewFeatures.Chat));

            store.Save(NewFeatures.MarkSeen(loaded, NewFeatures.Chat) with
            {
                SidebarOrder = "meetings",
                SidebarWidth = 320,
                MeetingFolderOrder = ["b", "a"]
            });
            var reloaded = new SettingsStore(path, new InMemorySecretStore()).Load();
            Assert.Equal("meetings", reloaded.SidebarOrder);
            Assert.Equal(320, reloaded.SidebarWidth);
            Assert.Equal(["b", "a"], reloaded.MeetingFolderOrder);
            Assert.False(NewFeatures.IsNew(reloaded, NewFeatures.Chat));
            Assert.Same(reloaded, NewFeatures.MarkSeen(reloaded, NewFeatures.Chat));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
