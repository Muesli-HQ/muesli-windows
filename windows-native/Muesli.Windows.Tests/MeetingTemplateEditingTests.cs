using Muesli.Windows.Services;

namespace Muesli.Windows.Tests;

public sealed class MeetingTemplateEditingTests
{
    private static readonly PersistedMeetingTemplate[] Saved =
    [
        new() { Id = "one", Name = "Board update", Prompt = "Decisions first." },
        new() { Id = "two", Name = "Site visit", Prompt = "List hazards." }
    ];

    [Fact]
    public void Names_must_be_present_unique_and_not_built_in()
    {
        Assert.Equal("Enter a template name.", MeetingTemplateEditing.NameProblem(Saved, null, "  "));
        Assert.NotNull(MeetingTemplateEditing.NameProblem(Saved, null, " board UPDATE "));
        Assert.Null(MeetingTemplateEditing.NameProblem(Saved, "one", "Board Update"));
        Assert.NotNull(MeetingTemplateEditing.NameProblem(Saved, "one", MeetingSummaryService.BuiltInTemplateNames[0]));
        Assert.Null(MeetingTemplateEditing.NameProblem(Saved, null, "Customer follow-up"));
    }

    [Fact]
    public void A_prompt_is_required()
    {
        Assert.Equal("Enter the prompt instructions for this template.", MeetingTemplateEditing.PromptProblem("\r\n "));
        Assert.Null(MeetingTemplateEditing.PromptProblem("List the owners."));
    }

    [Fact]
    public void Saving_replaces_in_place_or_appends()
    {
        var renamed = Saved[0] with { Name = "Board notes" };
        Assert.Equal(["Board notes", "Site visit"], MeetingTemplateEditing.With(Saved, renamed).Select(template => template.Name));

        var added = new PersistedMeetingTemplate { Id = "three", Name = "Retro" };
        Assert.Equal(["one", "two", "three"], MeetingTemplateEditing.With(Saved, added).Select(template => template.Id));
    }

    [Fact]
    public void The_default_notes_template_follows_a_rename_and_resets_on_delete()
    {
        var settings = new MuesliSettings { MeetingSummaryTemplate = "Board update" };

        Assert.Equal("Board notes", MeetingTemplateEditing.FollowDefault(settings, "Board update", "Board notes").MeetingSummaryTemplate);
        Assert.Equal(
            MeetingSummaryService.NormalizeTemplateName(null),
            MeetingTemplateEditing.FollowDefault(settings, "Board update", null).MeetingSummaryTemplate);
        Assert.Same(settings, MeetingTemplateEditing.FollowDefault(settings, "Site visit", null));
    }

    [Fact]
    public void Every_built_in_template_has_its_own_menu_icon()
    {
        var glyphs = MeetingSummaryService.BuiltInTemplateNames.Select(name => MeetingTemplateEditing.BuiltInIcon(name)?.Glyph).ToList();

        Assert.DoesNotContain(null, glyphs);
        Assert.Equal(glyphs.Count, glyphs.Distinct().Count());
        Assert.Null(MeetingTemplateEditing.BuiltInIcon("Board update"));
    }

    [Fact]
    public void Icon_names_are_shared_with_macos_and_unknown_ones_fall_back()
    {
        Assert.Equal(32, MeetingTemplateEditing.Icons.Count);
        Assert.Equal(32, MeetingTemplateEditing.Icons.Select(icon => icon.Name).Distinct().Count());
        Assert.Equal(32, MeetingTemplateEditing.Icons.Select(icon => icon.Glyph).Distinct().Count());
        Assert.Equal("Launch", MeetingTemplateEditing.Icon("rocket.fill").Label);
        Assert.Equal("Notes", MeetingTemplateEditing.Icon("no.such.symbol").Label);
        Assert.Equal("Notes", MeetingTemplateEditing.Icon(null).Label);
        Assert.Equal(MeetingTemplateEditing.FallbackIconName, new PersistedMeetingTemplate().Icon);
    }
}
