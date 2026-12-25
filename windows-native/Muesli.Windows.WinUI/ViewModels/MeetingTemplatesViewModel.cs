using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Muesli.Windows.Core.Contracts;
using Muesli.Windows.Services;
using Muesli.Windows.WinUI.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed record MeetingTemplateListItem(PersistedMeetingTemplate Template)
{
    public string Name => Template.Name;
    public string Prompt => Template.Prompt;
    public string Glyph => MeetingTemplateEditing.Icon(Template.Icon).Glyph;
    public string EditLabel => $"Edit {Name}";
    public string DeleteLabel => $"Delete {Name}";
}

public partial class MeetingTemplatesViewModel(
    WinUiLibraryContext library,
    WinUiSettingsContext settings,
    IAppDialogService dialogs) : ObservableObject
{
    private PersistedMeetingTemplate? _editing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsList), nameof(ShowsEmptyState))]
    public partial IReadOnlyList<MeetingTemplateListItem> Templates { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBrowsing), nameof(ShowsList), nameof(ShowsEmptyState), nameof(EditorTitle), nameof(SaveLabel), nameof(SaveGlyph))]
    public partial bool IsEditorOpen { get; private set; }

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Prompt { get; set; } = "";
    [ObservableProperty] public partial MeetingTemplateIcon Icon { get; set; } = MeetingTemplateEditing.Icon(null);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNameError))]
    public partial string NameError { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPromptError))]
    public partial string PromptError { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFailure))]
    public partial string Failure { get; private set; } = "";

    public IReadOnlyList<MeetingTemplateIcon> Icons => MeetingTemplateEditing.Icons;
    public bool IsBrowsing => !IsEditorOpen;
    public bool ShowsList => IsBrowsing && Templates.Count > 0;
    public bool ShowsEmptyState => IsBrowsing && Templates.Count == 0;
    public bool HasNameError => NameError.Length > 0;
    public bool HasPromptError => PromptError.Length > 0;
    public bool HasFailure => Failure.Length > 0;
    public string EditorTitle => _editing is null ? "New template" : "Edit template";
    public string SaveLabel => _editing is null ? "Create template" : "Save changes";
    public string SaveGlyph => _editing is null ? "\uE710" : "\uE73E";

    public void Load() => Templates = library.LoadMeetingTemplates()
        .Select(template => new MeetingTemplateListItem(template))
        .ToList();

    partial void OnNameChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) NameError = "";
    }

    partial void OnPromptChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value)) PromptError = "";
    }

    [RelayCommand]
    private void Create() => OpenEditor(null);

    [RelayCommand]
    private void Edit(MeetingTemplateListItem? item)
    {
        if (item is not null) OpenEditor(item.Template);
    }

    [RelayCommand]
    private void Cancel() => IsEditorOpen = false;

    [RelayCommand]
    private void DismissFailure() => Failure = "";

    private void OpenEditor(PersistedMeetingTemplate? template)
    {
        _editing = template;
        Name = template?.Name ?? "";
        Prompt = template?.Prompt ?? "";
        Icon = MeetingTemplateEditing.Icon(template?.Icon);
        NameError = "";
        PromptError = "";
        Failure = "";
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void Save()
    {
        try
        {
            var templates = library.LoadMeetingTemplates();
            NameError = MeetingTemplateEditing.NameProblem(templates, _editing?.Id, Name) ?? "";
            PromptError = MeetingTemplateEditing.PromptProblem(Prompt) ?? "";
            if (HasNameError || HasPromptError) return;

            var saved = new PersistedMeetingTemplate
            {
                Id = _editing?.Id ?? $"template_{Guid.NewGuid():N}",
                Name = Name.Trim(),
                Prompt = Prompt.Trim(),
                Icon = Icon.Name
            };
            library.SaveMeetingTemplates(MeetingTemplateEditing.With(templates, saved));
            if (_editing is { } previous) KeepDefault(previous.Name, saved.Name);
            Load();
            IsEditorOpen = false;
        }
        catch (Exception exception)
        {
            Failure = $"The template could not be saved: {exception.Message}";
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DeleteAsync(MeetingTemplateListItem? item)
    {
        if (item is null) return;
        var choice = await dialogs.ConfirmDestructiveAsync(
            "This template will be permanently removed. Existing meeting notes will not change.",
            $"Delete “{item.Name}”?", "Delete", "Cancel");
        if (choice != AppDialogChoice.Primary) return;
        try
        {
            library.SaveMeetingTemplates(library.LoadMeetingTemplates().Where(template => template.Id != item.Template.Id));
            KeepDefault(item.Name, null);
            Failure = "";
        }
        catch (Exception exception)
        {
            Failure = $"The template could not be deleted: {exception.Message}";
        }
        Load();
    }

    private void KeepDefault(string previousName, string? currentName)
    {
        var current = settings.Load();
        var next = MeetingTemplateEditing.FollowDefault(current, previousName, currentName);
        if (!ReferenceEquals(current, next)) settings.Save(next);
    }
}
