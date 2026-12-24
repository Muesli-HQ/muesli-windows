using CommunityToolkit.Mvvm.ComponentModel;
using Muesli.Windows.Services;

namespace Muesli.Windows.WinUI.ViewModels;

public sealed partial class ModelMenuViewModel(
    string key,
    string label,
    IReadOnlyList<SummaryModelPreset> presets,
    Func<MuesliSettings, string> read,
    Func<MuesliSettings, string, MuesliSettings> write) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;

    [ObservableProperty] public partial IReadOnlyList<SettingsChoice> Choices { get; private set; } = [];
    [ObservableProperty] public partial SettingsChoice? Selected { get; set; }
    [ObservableProperty] public partial string CustomId { get; set; } = "";

    public MuesliSettings WithSelected(MuesliSettings settings) => Selected is { } choice ? write(settings, choice.Id) : settings;

    public MuesliSettings WithCustom(MuesliSettings settings) =>
        write(settings, ModelMenu.AfterCustomEdit(presets, read(settings), CustomId));

    public void Show(MuesliSettings settings)
    {
        ShowChoices(settings);
        ShowCustomId(settings);
    }

    public void ShowChoices(MuesliSettings settings)
    {
        var saved = read(settings);
        Choices = BoundLists.Same(Choices, ModelMenu.WithSaved(presets, saved).Select(model => new SettingsChoice(model.Id, model.Label)).ToList());
        var selected = ModelMenu.SelectedId(presets, saved);
        Selected = null;
        Selected = Choices.FirstOrDefault(choice => choice.Id == selected);
    }

    public void ShowCustomId(MuesliSettings settings) => CustomId = ModelMenu.CustomText(presets, read(settings));
}
